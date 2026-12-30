using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ModContractVerifier;

internal sealed record HotspotFinding(
    string ModName,
    string ModVersion,
    string TypeName,
    string MethodName,
    int Score,
    bool AlreadyHooked,
    bool HasLoop,
    List<string> Signals);

internal sealed record ModHotspotSummary(
    string ModName,
    string ModVersion,
    int HotMethodsScanned,
    int UnhookedHotspots,
    int AlreadyHookedHotspots,
    int GpuRtFindings,
    int LinqGcFindings,
    string? TopFindingSummary);

internal static class HotspotScanner
{
    private static readonly HashSet<string> ColdMethodExact = new(StringComparer.Ordinal)
    {
        "Load",
        "OnModLoad",
        "PostSetupContent",
        "AddRecipes",
        "SetStaticDefaults",
        "SetDefaults",
        "Unload",
        "OnWorldLoad",
        "OnWorldUnload",
        "ModifyWorldGenTasks",
        "SaveData",
        "LoadData",
        "NetSend",
        "NetReceive",
        "SendExtraAI",
        "ReceiveExtraAI",
        "SetupContent",
        "Dispose",
        "Clear",
        "Reset",
        ".ctor",
        ".cctor",
    };

    private static readonly string[] HotNameKeywords =
    {
        "Draw",
        "Render",
        "Prepare",
        "Monolith",
        "EndCapture",
        "Capture",
        "TileLight",
        "ApplyLight",
        "PostUpdate",
        "PreUpdate",
        "UpdateUI",
        "UpdateParticles",
        "UpdateAll",
        "ModifyScreenPosition",
        "ModifyTransformMatrix",
        "PreAI",
        "PostAI",
        "AI",
        "SpawnParticle",
        "AddParticle",
    };

    private static readonly HashSet<string> LinqHotMethods = new(StringComparer.Ordinal)
    {
        "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending",
        "Where", "Select", "SelectMany",
        "ToList", "ToArray", "ToHashSet", "ToDictionary",
        "Any", "All", "Count", "First", "FirstOrDefault", "Last", "LastOrDefault", "Single", "SingleOrDefault",
        "Distinct", "GroupBy", "Concat", "Union", "Except", "Intersect",
    };

    private static readonly HashSet<string> EntityArrayFields = new(StringComparer.Ordinal)
    {
        "projectile", "npc", "dust", "gore", "item",
    };

    private static readonly HashSet<string> HeapCollectionTypes = new(StringComparer.Ordinal)
    {
        "System.Collections.Generic.List`1",
        "System.Collections.Generic.Dictionary`2",
        "System.Collections.Generic.HashSet`1",
        "System.Collections.Generic.Queue`1",
        "System.Collections.Generic.Stack`1",
        "System.Text.StringBuilder",
    };

    public static HashSet<(string TypeName, string MethodName)> BuildHookedMethodIndex(ContractManifest? manifest)
    {
        HashSet<(string, string)> set = new();
        if (manifest == null)
            return set;

        foreach (ModContract mod in manifest.Mods)
        {
            foreach (PatchContract patch in mod.Patches)
            {
                AddChecksToIndex(patch.Checks, set);
                if (patch.AnyOf != null)
                {
                    foreach (VariantCheck v in patch.AnyOf)
                        AddChecksToIndex(v.Checks, set);
                }
            }
        }

        return set;
    }

    private static void AddChecksToIndex(List<SymbolCheck>? checks, HashSet<(string, string)> set)
    {
        if (checks == null)
            return;

        foreach (SymbolCheck check in checks)
        {
            if (string.IsNullOrWhiteSpace(check.Type) || check.Methods == null)
                continue;
            string normType = ContractEvaluator.NormalizeTypeName(check.Type);
            foreach (MethodCheck mc in check.Methods)
            {
                if (!string.IsNullOrWhiteSpace(mc.Name))
                    set.Add((normType, mc.Name));
            }
        }
    }

    public static (ModHotspotSummary Summary, List<HotspotFinding> Findings) ScanMod(
        string modName,
        string modVersion,
        IReadOnlyList<AssemblyDefinition> assemblies,
        HashSet<(string TypeName, string MethodName)> hookedIndex)
    {
        List<HotspotFinding> findings = new();
        int hotMethodsScanned = 0;

        foreach (AssemblyDefinition asm in assemblies)
        {
            foreach (ModuleDefinition module in asm.Modules)
            {
                foreach (TypeDefinition top in module.Types)
                {
                    ScanTypeRecursive(modName, modVersion, top, hookedIndex, ref hotMethodsScanned, findings);
                }
            }
        }

        findings.Sort((a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0)
                return cmp;
            return string.Compare(a.TypeName + "::" + a.MethodName, b.TypeName + "::" + b.MethodName, StringComparison.Ordinal);
        });

        int unhooked = findings.Count(f => !f.AlreadyHooked);
        int hooked = findings.Count(f => f.AlreadyHooked);
        int gpuRt = findings.Count(f => !f.AlreadyHooked && f.Signals.Any(s =>
            s.StartsWith("GPU_", StringComparison.Ordinal) || s.StartsWith("RT_", StringComparison.Ordinal)));
        int linqGc = findings.Count(f => !f.AlreadyHooked && f.Signals.Any(s =>
            s.StartsWith("LINQ_", StringComparison.Ordinal) || s.StartsWith("HEAP_", StringComparison.Ordinal)));

        HotspotFinding? topUnhooked = findings.FirstOrDefault(f => !f.AlreadyHooked);
        string? topSummary = topUnhooked == null
            ? null
            : $"`{ShortTypeName(topUnhooked.TypeName)}.{topUnhooked.MethodName}` ({topUnhooked.Score}: {string.Join(", ", topUnhooked.Signals)})";

        ModHotspotSummary summary = new(
            modName,
            modVersion,
            hotMethodsScanned,
            unhooked,
            hooked,
            gpuRt,
            linqGc,
            topSummary);

        return (summary, findings);
    }

    private static void ScanTypeRecursive(
        string modName,
        string modVersion,
        TypeDefinition type,
        HashSet<(string TypeName, string MethodName)> hookedIndex,
        ref int hotMethodsScanned,
        List<HotspotFinding> findings)
    {
        string normType = ContractEvaluator.NormalizeTypeName(type.FullName);

        foreach (MethodDefinition method in type.Methods)
        {
            if (!method.HasBody || method.IsAbstract)
                continue;
            if (!IsHotMethodCandidate(method.Name))
                continue;

            hotMethodsScanned++;
            HotspotFinding? finding = AnalyzeHotMethod(modName, modVersion, normType, method, hookedIndex);
            if (finding != null)
                findings.Add(finding);
        }

        if (type.HasNestedTypes)
        {
            foreach (TypeDefinition nested in type.NestedTypes)
                ScanTypeRecursive(modName, modVersion, nested, hookedIndex, ref hotMethodsScanned, findings);
        }
    }

    private static bool IsHotMethodCandidate(string methodName)
    {
        if (ColdMethodExact.Contains(methodName))
            return false;
        if (methodName.StartsWith("get_", StringComparison.Ordinal) ||
            methodName.StartsWith("set_", StringComparison.Ordinal) ||
            methodName.StartsWith("add_", StringComparison.Ordinal) ||
            methodName.StartsWith("remove_", StringComparison.Ordinal))
            return false;

        foreach (string kw in HotNameKeywords)
        {
            if (methodName == kw || methodName.Contains(kw, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static bool IsDrawOrLightMethod(string methodName)
    {
        return methodName.Contains("Draw", StringComparison.Ordinal) ||
               methodName.Contains("Render", StringComparison.Ordinal) ||
               methodName.Contains("Prepare", StringComparison.Ordinal) ||
               methodName.Contains("Light", StringComparison.Ordinal) ||
               methodName.Contains("Capture", StringComparison.Ordinal) ||
               methodName.Contains("Monolith", StringComparison.Ordinal);
    }

    private static HotspotFinding? AnalyzeHotMethod(
        string modName,
        string modVersion,
        string normType,
        MethodDefinition method,
        HashSet<(string TypeName, string MethodName)> hookedIndex)
    {
        var instructions = method.Body.Instructions;
        if (instructions.Count == 0)
            return null;

        HashSet<int> coldOffsets = HotPathAuditor.CollectCatchHandlerOffsets(method.Body);

        bool hasLoop = false;
        int gpuGetData = 0;
        int rtPreserve = 0;
        int rtAlloc = 0;
        int rtSwitch = 0;
        int linqCalls = 0;
        int sbBegin = 0;
        int sbEnd = 0;
        int entityArrayLoads = 0;
        int heapAllocs = 0;
        HashSet<string> linqNames = new(StringComparer.Ordinal);
        HashSet<string> entityFields = new(StringComparer.Ordinal);

        for (int i = 0; i < instructions.Count; i++)
        {
            Instruction ins = instructions[i];
            if (coldOffsets.Contains(ins.Offset))
                continue;

            if (ins.Operand is Instruction target && target.Offset <= ins.Offset)
                hasLoop = true;

            switch (ins.OpCode.Code)
            {
                case Code.Newarr:
                    heapAllocs++;
                    break;

                case Code.Box:
                    heapAllocs++;
                    break;

                case Code.Newobj:
                    if (ins.Operand is MethodReference ctorRef && ctorRef.DeclaringType != null)
                    {
                        string declNorm = ContractEvaluator.NormalizeTypeName(ctorRef.DeclaringType.FullName);
                        string stripped = StripGenericArgs(declNorm);

                        if (stripped == "Microsoft.Xna.Framework.Graphics.RenderTarget2D")
                        {
                            rtAlloc++;
                            if (PassesPreserveContents(instructions, i, ctorRef))
                                rtPreserve++;
                        }
                        else if (HeapCollectionTypes.Contains(stripped))
                        {
                            heapAllocs++;
                        }
                    }
                    break;

                case Code.Ldsfld:
                    if (ins.Operand is FieldReference fr &&
                        fr.DeclaringType != null &&
                        ContractEvaluator.NormalizeTypeName(fr.DeclaringType.FullName) == "Terraria.Main" &&
                        EntityArrayFields.Contains(fr.Name))
                    {
                        entityArrayLoads++;
                        entityFields.Add(fr.Name);
                    }
                    break;

                case Code.Call:
                case Code.Callvirt:
                    if (ins.Operand is MethodReference mr && mr.DeclaringType != null)
                    {
                        string declNorm = ContractEvaluator.NormalizeTypeName(mr.DeclaringType.FullName);
                        string stripped = StripGenericArgs(declNorm);

                        if (stripped == "Microsoft.Xna.Framework.Graphics.Texture2D" && mr.Name == "GetData")
                        {
                            gpuGetData++;
                        }
                        else if (stripped == "Microsoft.Xna.Framework.Graphics.GraphicsDevice" &&
                                 (mr.Name == "SetRenderTarget" || mr.Name == "SetRenderTargets"))
                        {
                            rtSwitch++;
                        }
                        else if (stripped == "System.Linq.Enumerable" && LinqHotMethods.Contains(mr.Name))
                        {
                            linqCalls++;
                            if (linqNames.Count < 3)
                                linqNames.Add(mr.Name);
                        }
                        else if (stripped == "Microsoft.Xna.Framework.Graphics.SpriteBatch")
                        {
                            if (mr.Name == "Begin")
                                sbBegin++;
                            else if (mr.Name == "End")
                                sbEnd++;
                        }
                        else if (stripped == "System.String" &&
                                 (mr.Name == "Concat" || mr.Name == "Format" || mr.Name == "Join"))
                        {
                            heapAllocs++;
                        }
                    }
                    break;
            }
        }

        int score = 0;
        List<string> signals = new();
        bool isDrawOrLight = IsDrawOrLightMethod(method.Name);

        if (gpuGetData > 0)
        {
            score += 100 + Math.Min(30, (gpuGetData - 1) * 15);
            signals.Add($"GPU_GETDATA x{gpuGetData}");
        }

        if (rtPreserve > 0)
        {
            score += 85;
            signals.Add($"RT_PRESERVE x{rtPreserve}");
        }

        if (rtAlloc > 0)
        {
            score += 75;
            signals.Add($"RT_ALLOC_HOT x{rtAlloc}");
        }

        if (rtSwitch > 0)
        {
            score += 45 + Math.Min(30, (rtSwitch - 1) * 10);
            signals.Add($"RT_SWITCH x{rtSwitch}");
        }

        if (linqCalls > 0)
        {
            score += 35 + Math.Min(25, (linqCalls - 1) * 5) + (hasLoop ? 15 : 0);
            signals.Add($"LINQ_HOT x{linqCalls} ({string.Join("/", linqNames)})");
        }

        if (isDrawOrLight && hasLoop && entityArrayLoads > 0)
        {
            score += 30;
            signals.Add($"ENTITY_LOOP_DRAW ({string.Join("/", entityFields)})");
        }

        int sbFlushes = Math.Min(sbBegin, sbEnd);
        if (isDrawOrLight && sbFlushes > 0)
        {
            score += 20 + Math.Min(20, (sbFlushes - 1) * 5);
            signals.Add($"SB_FLUSH x{sbFlushes}");
        }

        // Only surface heap churn when there are multiple allocations (or loop + alloc) to keep noise low.
        if (heapAllocs >= 3 || (hasLoop && heapAllocs >= 2))
        {
            score += 15 + Math.Min(20, (heapAllocs - 2) * 3);
            signals.Add($"HEAP_ALLOC_HOT x{heapAllocs}");
        }

        if (score < 35)
            return null;

        bool alreadyHooked = hookedIndex.Contains((normType, method.Name)) ||
                             hookedIndex.Contains((normType, "*"));

        return new HotspotFinding(
            modName,
            modVersion,
            normType,
            method.Name,
            score,
            alreadyHooked,
            hasLoop,
            signals);
    }

    private static bool PassesPreserveContents(
        Mono.Collections.Generic.Collection<Instruction> instructions,
        int newobjIndex,
        MethodReference ctorRef)
    {
        if (ctorRef.Parameters.Count == 0 || newobjIndex <= 0)
            return false;

        ParameterDefinition lastParam = ctorRef.Parameters[^1];
        string lastType = ContractEvaluator.NormalizeTypeName(lastParam.ParameterType.FullName);
        if (lastType != "Microsoft.Xna.Framework.Graphics.RenderTargetUsage")
            return false;

        // RenderTargetUsage.PreserveContents == 1 in XNA/FNA/MonoGame.
        Instruction prev = instructions[newobjIndex - 1];
        if (prev.OpCode.Code == Code.Ldc_I4_1)
            return true;
        if ((prev.OpCode.Code == Code.Ldc_I4_S && prev.Operand is sbyte sb && sb == 1) ||
            (prev.OpCode.Code == Code.Ldc_I4 && prev.Operand is int iv && iv == 1))
            return true;

        return false;
    }

    public static string BuildMarkdownReport(
        List<ModHotspotSummary> summaries,
        List<HotspotFinding> allFindings,
        int topN)
    {
        StringBuilder sb = new();
        sb.AppendLine("## UltraOptimizer Target-Mod IL Lag & Hotspot Report");
        sb.AppendLine();
        sb.AppendLine("Static IL scan of live Steam Workshop `.tmod` archives flagging unhooked GPU stalls (`Texture2D.GetData`), mobile TBDR traps (`RenderTargetUsage.PreserveContents`, hot `RenderTarget2D` allocations/switches), 60 FPS LINQ/GC churn, draw-path entity loops, and `SpriteBatch` flushes.");
        sb.AppendLine();

        sb.AppendLine("### Per-Mod Overview");
        sb.AppendLine();
        sb.AppendLine("| Mod | Version | Hot Methods | Unhooked Hotspots | Already Hooked | GPU/RT | LINQ/GC | Top Unhooked Candidate |");
        sb.AppendLine("| --- | --- | ---: | ---: | ---: | ---: | ---: | --- |");

        foreach (ModHotspotSummary s in summaries)
        {
            sb.AppendLine($"| `{s.ModName}` | `{s.ModVersion}` | {s.HotMethodsScanned} | {s.UnhookedHotspots} | {s.AlreadyHookedHotspots} | {s.GpuRtFindings} | {s.LinqGcFindings} | {s.TopFindingSummary ?? "-"} |");
        }

        List<HotspotFinding> topUnhooked = allFindings
            .Where(f => !f.AlreadyHooked)
            .OrderByDescending(f => f.Score)
            .ThenBy(f => f.ModName, StringComparer.Ordinal)
            .Take(topN)
            .ToList();

        sb.AppendLine();
        sb.AppendLine($"### Top {topUnhooked.Count} Unoptimized Hotspots (Not Yet Hooked by UltraOptimizer)");
        sb.AppendLine();
        sb.AppendLine("| # | Score | Mod | Type::Method | Loop | IL Lag Signals |");
        sb.AppendLine("| ---: | ---: | --- | --- | :---: | --- |");

        for (int i = 0; i < topUnhooked.Count; i++)
        {
            HotspotFinding f = topUnhooked[i];
            string loopTag = f.HasLoop ? "yes" : "-";
            sb.AppendLine($"| {i + 1} | **{f.Score}** | `{f.ModName}` | `{f.TypeName}::{f.MethodName}` | {loopTag} | {string.Join("; ", f.Signals)} |");
        }

        return sb.ToString();
    }

    private static string ShortTypeName(string fullName)
    {
        int dot = fullName.LastIndexOf('.');
        return dot >= 0 && dot + 1 < fullName.Length ? fullName[(dot + 1)..] : fullName;
    }

    private static string StripGenericArgs(string name)
    {
        int lt = name.IndexOf('<');
        return lt >= 0 ? name[..lt] : name;
    }
}
