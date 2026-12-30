using System.Text;
using System.Text.Json;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ModContractVerifier;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static int Main(string[] args)
    {
        if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
        {
            PrintUsage();
            return 0;
        }

        if (args.Contains("--self-test"))
        {
            return RunSelfTest();
        }

        if (args.Contains("--audit-hotpaths"))
        {
            return RunHotPathAudit(args);
        }

        if (args.Contains("--scan-hotspots"))
        {
            return RunHotspotScan(args);
        }

        string? contractsPath = null;
        string? modsDir = null;
        string? modFilterRaw = null;
        string? markdownSummaryPath = null;
        bool strictMissing = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--contracts" when i + 1 < args.Length:
                    contractsPath = args[++i];
                    break;
                case "--mods-dir" when i + 1 < args.Length:
                    modsDir = args[++i];
                    break;
                case "--mod" when i + 1 < args.Length:
                    modFilterRaw = args[++i];
                    break;
                case "--markdown-summary" when i + 1 < args.Length:
                    markdownSummaryPath = args[++i];
                    break;
                case "--strict-missing":
                    strictMissing = true;
                    break;
                default:
                    Console.Error.WriteLine($"Unknown or incomplete argument: {args[i]}");
                    PrintUsage();
                    return 2;
            }
        }

        if (string.IsNullOrWhiteSpace(contractsPath) || string.IsNullOrWhiteSpace(modsDir))
        {
            Console.Error.WriteLine("Both --contracts and --mods-dir are required.");
            PrintUsage();
            return 2;
        }

        if (!File.Exists(contractsPath))
        {
            Console.Error.WriteLine($"Contracts file not found: {contractsPath}");
            return 2;
        }

        if (!Directory.Exists(modsDir))
        {
            Console.Error.WriteLine($"Mods directory not found: {modsDir}");
            return 2;
        }

        ContractManifest? manifest = JsonSerializer.Deserialize<ContractManifest>(File.ReadAllText(contractsPath), JsonOptions);
        if (manifest == null || manifest.Mods.Count == 0)
        {
            Console.Error.WriteLine("Contracts manifest is empty or invalid.");
            return 2;
        }

        HashSet<string>? modFilter = null;
        if (!string.IsNullOrWhiteSpace(modFilterRaw))
        {
            modFilter = new HashSet<string>(
                modFilterRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                StringComparer.OrdinalIgnoreCase);
        }

        Dictionary<string, TmodHeaderInfo> discoveredMods = DiscoverTmods(modsDir);
        Console.WriteLine($"Discovered {discoveredMods.Count} unique mod archive(s) under '{modsDir}'.");

        bool isGitHubActions = string.Equals(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase);
        List<ModEvaluationResult> results = new();

        foreach (ModContract modContract in manifest.Mods)
        {
            if (modFilter != null && !modFilter.Contains(modContract.ModName))
                continue;

            if (!discoveredMods.TryGetValue(modContract.ModName, out TmodHeaderInfo header))
            {
                results.Add(new ModEvaluationResult(
                    modContract.ModName,
                    string.IsNullOrWhiteSpace(modContract.DisplayName) ? modContract.ModName : modContract.DisplayName,
                    Version: null,
                    Present: false,
                    LoadError: null,
                    Patches: new List<PatchEvaluationResult>()));

                if (isGitHubActions && strictMissing)
                {
                    Console.WriteLine($"::error title=Missing Target Mod::{modContract.ModName} (.tmod not found in {modsDir})");
                }
                else if (isGitHubActions)
                {
                    Console.WriteLine($"::warning title=Skipped Target Mod::{modContract.ModName} (.tmod not present; skipped)");
                }
                continue;
            }

            try
            {
                using LoadedTmod loaded = TmodReader.LoadAssemblies(header.FilePath);
                ModEvaluationResult eval = ContractEvaluator.EvaluateMod(modContract, loaded.Assemblies, loaded.ModVersion);
                results.Add(eval);

                foreach (PatchEvaluationResult pr in eval.Patches)
                {
                    if (!pr.Passed && isGitHubActions)
                    {
                        string level = pr.Optional ? "warning" : "error";
                        string fileAttr = string.IsNullOrWhiteSpace(pr.SourceFile) ? "" : $" file={pr.SourceFile},";
                        string msg = EscapeGitHubAnnotation(string.Join(" | ", pr.Errors));
                        Console.WriteLine($"::{level}{fileAttr}title={eval.ModName} v{eval.Version} - {pr.PatchId}::{msg}");
                    }
                }
            }
            catch (Exception ex)
            {
                results.Add(new ModEvaluationResult(
                    modContract.ModName,
                    string.IsNullOrWhiteSpace(modContract.DisplayName) ? modContract.ModName : modContract.DisplayName,
                    Version: header.ModVersion,
                    Present: true,
                    LoadError: ex.Message,
                    Patches: new List<PatchEvaluationResult>()));

                if (isGitHubActions)
                {
                    Console.WriteLine($"::error title={modContract.ModName} load failure::{EscapeGitHubAnnotation(ex.Message)}");
                }
            }
        }

        PrintConsoleReport(results);

        if (!string.IsNullOrWhiteSpace(markdownSummaryPath))
        {
            string md = BuildMarkdownSummary(results);
            File.AppendAllText(markdownSummaryPath, md + Environment.NewLine, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        int requiredFailures = results.Sum(r =>
            (r.LoadError != null ? 1 : 0) +
            r.Patches.Count(p => !p.Passed && !p.Optional));

        int missingCount = results.Count(r => !r.Present);
        int checkedMods = results.Count(r => r.Present);

        if (checkedMods == 0)
        {
            Console.Error.WriteLine("ERROR: Zero target mods were checked.");
            return 1;
        }

        if (strictMissing && missingCount > 0)
        {
            Console.Error.WriteLine($"ERROR: {missingCount} target mod(s) missing under --strict-missing.");
            return 1;
        }

        if (requiredFailures > 0)
        {
            Console.Error.WriteLine($"FAILED: {requiredFailures} required hook/IL contract failure(s) detected.");
            return 1;
        }

        Console.WriteLine($"PASSED: All required hook contracts verified across {checkedMods} mod(s).");
        return 0;
    }

    private static Dictionary<string, TmodHeaderInfo> DiscoverTmods(string modsDir)
    {
        Dictionary<string, TmodHeaderInfo> map = new(StringComparer.OrdinalIgnoreCase);

        foreach (string path in Directory.EnumerateFiles(modsDir, "*.tmod", SearchOption.AllDirectories))
        {
            try
            {
                TmodHeaderInfo info = TmodReader.ReadHeader(path);
                if (!map.TryGetValue(info.ModName, out TmodHeaderInfo existing) ||
                    CompareTmodRecency(info, existing) > 0)
                {
                    map[info.ModName] = info;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Warning: skipping unreadable .tmod '{path}': {ex.Message}");
            }
        }

        return map;
    }

    private static int CompareTmodRecency(TmodHeaderInfo a, TmodHeaderInfo b)
    {
        int tmlCmp = CompareVersions(a.TmlVersion, b.TmlVersion);
        if (tmlCmp != 0)
            return tmlCmp;
        return CompareVersions(a.ModVersion, b.ModVersion);
    }

    private static int CompareVersions(string a, string b)
    {
        string cleanA = a.Split('-', '+')[0].Trim();
        string cleanB = b.Split('-', '+')[0].Trim();
        if (Version.TryParse(cleanA, out Version? va) && Version.TryParse(cleanB, out Version? vb))
            return va.CompareTo(vb);
        return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static void PrintConsoleReport(List<ModEvaluationResult> results)
    {
        Console.WriteLine();
        foreach (ModEvaluationResult mod in results)
        {
            if (!mod.Present)
            {
                Console.WriteLine($"[MISSING] {mod.ModName} ({mod.DisplayName})");
                continue;
            }

            if (mod.LoadError != null)
            {
                Console.WriteLine($"[ERROR]   {mod.ModName} v{mod.Version}: failed to read archive: {mod.LoadError}");
                continue;
            }

            int reqPass = mod.Patches.Count(p => !p.Optional && p.Passed);
            int reqTotal = mod.Patches.Count(p => !p.Optional);
            int optPass = mod.Patches.Count(p => p.Optional && p.Passed);
            int optTotal = mod.Patches.Count(p => p.Optional);
            string status = reqPass == reqTotal ? "PASS" : "FAIL";

            Console.WriteLine($"[{status}]    {mod.ModName} v{mod.Version} - required {reqPass}/{reqTotal}, optional {optPass}/{optTotal}");
            foreach (PatchEvaluationResult p in mod.Patches)
            {
                string tag = p.Passed ? "OK" : (p.Optional ? "OPT-MISS" : "BROKEN");
                string variant = string.IsNullOrEmpty(p.MatchedVariant) ? "" : $" ({p.MatchedVariant})";
                if (!p.Passed)
                {
                    Console.WriteLine($"          - [{tag}] {p.PatchId} [{p.SourceFile}]: {string.Join(" ; ", p.Errors)}");
                }
                else if (!string.IsNullOrEmpty(variant))
                {
                    Console.WriteLine($"          - [{tag}] {p.PatchId}{variant}");
                }
            }
        }
        Console.WriteLine();
    }

    private static string BuildMarkdownSummary(List<ModEvaluationResult> results)
    {
        StringBuilder sb = new();
        sb.AppendLine("## UltraOptimizer Target-Mod Hook & IL Compatibility Report");
        sb.AppendLine();
        sb.AppendLine("| Mod | Version | Status | Required | Optional | Notes |");
        sb.AppendLine("| --- | --- | --- | ---: | ---: | --- |");

        List<string> failureDetails = new();

        foreach (ModEvaluationResult mod in results)
        {
            if (!mod.Present)
            {
                sb.AppendLine($"| `{mod.ModName}` | - | MISSING | - | - | Archive not downloaded |");
                continue;
            }

            if (mod.LoadError != null)
            {
                sb.AppendLine($"| `{mod.ModName}` | `{mod.Version ?? "?"}` | ERROR | 0/0 | 0/0 | Load error |");
                failureDetails.Add($"- **`{mod.ModName}`**: archive load error: `{mod.LoadError}`");
                continue;
            }

            int reqPass = mod.Patches.Count(p => !p.Optional && p.Passed);
            int reqTotal = mod.Patches.Count(p => !p.Optional);
            int optPass = mod.Patches.Count(p => p.Optional && p.Passed);
            int optTotal = mod.Patches.Count(p => p.Optional);
            string status = reqPass == reqTotal ? "PASS" : "FAIL";

            List<string> variantNotes = mod.Patches
                .Where(p => p.Passed && !string.IsNullOrEmpty(p.MatchedVariant))
                .Select(p => $"{p.PatchId}: {p.MatchedVariant}")
                .ToList();

            string notes = variantNotes.Count > 0 ? string.Join("; ", variantNotes) : "-";
            sb.AppendLine($"| `{mod.ModName}` | `{mod.Version}` | **{status}** | {reqPass}/{reqTotal} | {optPass}/{optTotal} | {notes} |");

            foreach (PatchEvaluationResult p in mod.Patches.Where(x => !x.Passed))
            {
                string kind = p.Optional ? "OPTIONAL" : "REQUIRED";
                failureDetails.Add($"- **[{kind}] `{mod.ModName}` v{mod.Version} -> `{p.PatchId}`** (`{p.SourceFile}`): {string.Join(" ; ", p.Errors)}");
            }
        }

        if (failureDetails.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### Broken / Missing Symbols");
            foreach (string line in failureDetails)
                sb.AppendLine(line);
        }

        return sb.ToString();
    }

    private static string EscapeGitHubAnnotation(string s)
    {
        return s.Replace("%", "%25").Replace("\r", "%0D").Replace("\n", "%0A");
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Usage:");
        Console.WriteLine("  ModContractVerifier --contracts <path> --mods-dir <dir> [--mod <name1,name2>] [--markdown-summary <file>] [--strict-missing]");
        Console.WriteLine("  ModContractVerifier --self-test");
    }

    private static int RunSelfTest()
    {
        // Build a synthetic in-memory assembly with Cecil and assert every check kind passes/fails accurately.
        using AssemblyDefinition asm = AssemblyDefinition.CreateAssembly(
            new AssemblyNameDefinition("SyntheticMod", new Version(1, 2, 3, 0)),
            "SyntheticMod.dll",
            ModuleKind.Dll);

        ModuleDefinition mod = asm.MainModule;
        TypeReference voidRef = mod.TypeSystem.Void;
        TypeReference intRef = mod.TypeSystem.Int32;
        TypeReference boolRef = mod.TypeSystem.Boolean;
        TypeReference objRef = mod.TypeSystem.Object;

        TypeDefinition targetType = new(
            "SyntheticMod.Systems",
            "ParticleManager",
            TypeAttributes.Public | TypeAttributes.Class,
            objRef);
        mod.Types.Add(targetType);

        TypeDefinition nestedType = new(
            "",
            "InnerPool",
            TypeAttributes.NestedPublic | TypeAttributes.Class,
            objRef);
        targetType.NestedTypes.Add(nestedType);

        FieldDefinition activeField = new("ActiveCount", FieldAttributes.Public | FieldAttributes.Static, intRef);
        targetType.Fields.Add(activeField);

        MethodDefinition drawMethod = new(
            "DrawAll",
            MethodAttributes.Public | MethodAttributes.Static,
            voidRef);
        drawMethod.Parameters.Add(new ParameterDefinition("count", ParameterAttributes.None, intRef));
        ILProcessor il = drawMethod.Body.GetILProcessor();

        TypeReference fakeColor = new("Microsoft.Xna.Framework", "Color", mod, mod.TypeSystem.CoreLibrary);
        TypeReference fakeTex = new("Microsoft.Xna.Framework.Graphics", "Texture2D", mod, mod.TypeSystem.CoreLibrary);
        MethodReference getDataRef = new("GetData", voidRef, fakeTex) { HasThis = true };
        il.Emit(OpCodes.Ldc_I4_4);
        il.Emit(OpCodes.Newarr, fakeColor);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Callvirt, getDataRef);
        il.Emit(OpCodes.Ret);
        targetType.Methods.Add(drawMethod);

        TypeReference fakeEnum = new("System.Linq", "Enumerable", mod, mod.TypeSystem.CoreLibrary);
        MethodReference orderByRef = new("OrderBy", objRef, fakeEnum);
        MethodReference firstRef = new("First", objRef, fakeEnum);
        MethodDefinition nestedReset = new("Reset", MethodAttributes.Public, boolRef);
        ILProcessor nestedIl = nestedReset.Body.GetILProcessor();
        nestedIl.Emit(OpCodes.Call, orderByRef);
        nestedIl.Emit(OpCodes.Call, firstRef);
        nestedIl.Emit(OpCodes.Pop);
        nestedIl.Emit(OpCodes.Ldc_I4_1);
        nestedIl.Emit(OpCodes.Ret);
        nestedType.Methods.Add(nestedReset);

        ModContract contract = new()
        {
            ModName = "SyntheticMod",
            DisplayName = "Synthetic Mod",
            Patches = new List<PatchContract>
            {
                new()
                {
                    Id = "Pass.ExactSigAndIl",
                    SourceFile = "Test.cs",
                    Checks = new List<SymbolCheck>
                    {
                        new()
                        {
                            Type = "SyntheticMod.Systems.ParticleManager",
                            Fields = new List<FieldCheck>
                            {
                                new() { Name = "ActiveCount", IsStatic = true, FieldType = "System.Int32" }
                            },
                            Methods = new List<MethodCheck>
                            {
                                new()
                                {
                                    Name = "DrawAll",
                                    IsStatic = true,
                                    ReturnType = "System.Void",
                                    Params = new List<string> { "System.Int32" },
                                    IlOrdered = true,
                                    IlCalls = new List<IlMemberCheck>
                                    {
                                        new() { Opcode = "newarr", DeclaringType = "Microsoft.Xna.Framework.Color", MemberName = "Color" },
                                        new() { Opcode = "callvirt", DeclaringType = "Texture2D", MemberName = "GetData" }
                                    }
                                },
                                new()
                                {
                                    Name = "*",
                                    IncludeNestedTypes = true,
                                    IlOrdered = true,
                                    IlCalls = new List<IlMemberCheck>
                                    {
                                        new() { Opcode = "call", DeclaringType = "System.Linq.Enumerable", MemberName = "OrderBy" },
                                        new() { Opcode = "call", DeclaringType = "System.Linq.Enumerable", MemberName = "First" }
                                    }
                                }
                            }
                        },
                        new()
                        {
                            Type = "SyntheticMod.Systems.ParticleManager+InnerPool",
                            Methods = new List<MethodCheck>
                            {
                                new() { Name = "Reset", IsStatic = false, ReturnType = "System.Boolean", Params = new List<string>() }
                            }
                        }
                    }
                },
                new()
                {
                    Id = "Pass.AnyOfVariant",
                    SourceFile = "Test.cs",
                    AnyOf = new List<VariantCheck>
                    {
                        new()
                        {
                            Label = "v1 (removed)",
                            Checks = new List<SymbolCheck> { new() { Type = "SyntheticMod.Systems.OldRenderer" } }
                        },
                        new()
                        {
                            Label = "v2 (current)",
                            Checks = new List<SymbolCheck> { new() { Type = "SyntheticMod.Systems.ParticleManager" } }
                        }
                    }
                },
                new()
                {
                    Id = "Fail.WrongParamType",
                    SourceFile = "Test.cs",
                    Checks = new List<SymbolCheck>
                    {
                        new()
                        {
                            Type = "SyntheticMod.Systems.ParticleManager",
                            Methods = new List<MethodCheck>
                            {
                                new() { Name = "DrawAll", Params = new List<string> { "System.Single" } }
                            }
                        }
                    }
                },
                new()
                {
                    Id = "Fail.MissingIlCall",
                    SourceFile = "Test.cs",
                    Checks = new List<SymbolCheck>
                    {
                        new()
                        {
                            Type = "SyntheticMod.Systems.ParticleManager",
                            Methods = new List<MethodCheck>
                            {
                                new()
                                {
                                    Name = "DrawAll",
                                    IlCalls = new List<IlMemberCheck>
                                    {
                                        new() { Opcode = "anyCall", DeclaringType = "Enumerable", MemberName = "OrderBy" }
                                    }
                                }
                            }
                        }
                    }
                },
            }
        };

        ModEvaluationResult eval = ContractEvaluator.EvaluateMod(contract, new[] { asm }, "1.2.3");
        Dictionary<string, PatchEvaluationResult> byId = eval.Patches.ToDictionary(p => p.PatchId);

        List<string> failures = new();
        if (!byId["Pass.ExactSigAndIl"].Passed)
            failures.Add("Pass.ExactSigAndIl unexpectedly failed: " + string.Join("; ", byId["Pass.ExactSigAndIl"].Errors));
        if (!byId["Pass.AnyOfVariant"].Passed || byId["Pass.AnyOfVariant"].MatchedVariant != "v2 (current)")
            failures.Add("Pass.AnyOfVariant failed or wrong variant.");
        if (byId["Fail.WrongParamType"].Passed)
            failures.Add("Fail.WrongParamType unexpectedly passed.");
        if (byId["Fail.MissingIlCall"].Passed)
            failures.Add("Fail.MissingIlCall unexpectedly passed.");

        // Self-test HotPathAuditor: DrawAll has newarr Color (must fail NO_NEWARR); Reset has Enumerable.OrderBy (must fail NO_LINQ).
        HotPathRulesManifest hotRules = new()
        {
            Targets = new List<HotPathTargetRule>
            {
                new() { Type = "SyntheticMod.Systems.ParticleManager", Methods = new List<string> { "DrawAll" } },
                new() { Type = "SyntheticMod.Systems.ParticleManager+InnerPool", Methods = new List<string> { "Reset" } },
            }
        };
        List<HotPathMethodReport> hpReports = HotPathAuditor.AuditAssembly(new[] { asm }, hotRules);
        if (!hpReports[0].Violations.Any(v => v.RuleId == "NO_NEWARR"))
            failures.Add("HotPathAuditor failed to catch NO_NEWARR on DrawAll.");
        if (!hpReports[1].Violations.Any(v => v.RuleId == "NO_LINQ"))
            failures.Add("HotPathAuditor failed to catch NO_LINQ on InnerPool.Reset.");

        // Self-test HotspotScanner: DrawAll has Texture2D::GetData (must be flagged as GPU_GETDATA hotspot).
        var (_, hsFindings) = HotspotScanner.ScanMod("SyntheticMod", "1.2.3", new[] { asm }, new HashSet<(string, string)>());
        if (!hsFindings.Any(f => f.MethodName == "DrawAll" && f.Signals.Any(s => s.StartsWith("GPU_GETDATA", StringComparison.Ordinal))))
            failures.Add("HotspotScanner failed to detect GPU_GETDATA on DrawAll.");

        if (failures.Count > 0)
        {
            foreach (string f in failures)
                Console.Error.WriteLine("SELF-TEST FAIL: " + f);
            return 1;
        }

        Console.WriteLine("SELF-TEST PASSED: 7/7 synthetic assertions (contracts, IL, HotPathAuditor, HotspotScanner) verified.");
        return 0;
    }

    private static int RunHotPathAudit(string[] args)
    {
        string? tmodPath = null;
        string? dllPath = null;
        string? rulesPath = null;
        string? markdownSummaryPath = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--audit-hotpaths":
                    break;
                case "--tmod" when i + 1 < args.Length:
                    tmodPath = args[++i];
                    break;
                case "--dll" when i + 1 < args.Length:
                    dllPath = args[++i];
                    break;
                case "--rules" when i + 1 < args.Length:
                    rulesPath = args[++i];
                    break;
                case "--markdown-summary" when i + 1 < args.Length:
                    markdownSummaryPath = args[++i];
                    break;
                default:
                    Console.Error.WriteLine($"Unknown or incomplete argument for --audit-hotpaths: {args[i]}");
                    return 2;
            }
        }

        if (string.IsNullOrWhiteSpace(rulesPath) || (string.IsNullOrWhiteSpace(tmodPath) && string.IsNullOrWhiteSpace(dllPath)))
        {
            Console.Error.WriteLine("Usage: ModContractVerifier --audit-hotpaths (--tmod <file.tmod> | --dll <file.dll>) --rules <rules.json> [--markdown-summary <file>]");
            return 2;
        }

        HotPathRulesManifest? rules = JsonSerializer.Deserialize<HotPathRulesManifest>(File.ReadAllText(rulesPath), JsonOptions);
        if (rules == null || rules.Targets.Count == 0)
        {
            Console.Error.WriteLine("Hot-path rules manifest is empty or invalid.");
            return 2;
        }

        List<HotPathMethodReport> reports;
        string targetLabel;

        if (!string.IsNullOrWhiteSpace(tmodPath))
        {
            using LoadedTmod loaded = TmodReader.LoadAssemblies(tmodPath);
            targetLabel = $"{loaded.ModName} v{loaded.ModVersion}";
            reports = HotPathAuditor.AuditAssembly(loaded.Assemblies, rules);
        }
        else
        {
            targetLabel = Path.GetFileName(dllPath!);
            using AssemblyDefinition asm = AssemblyDefinition.ReadAssembly(
                dllPath!,
                new ReaderParameters { InMemory = true, ReadingMode = ReadingMode.Deferred, ReadSymbols = false });
            reports = HotPathAuditor.AuditAssembly(new[] { asm }, rules);
        }

        bool isGitHubActions = string.Equals(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase);
        int totalMethods = reports.Count;
        int cleanMethods = reports.Count(r => r.Found && r.Violations.Count == 0);
        int totalViolations = reports.Sum(r => r.Violations.Count);

        Console.WriteLine($"Hot-path IL audit ({targetLabel}): {cleanMethods}/{totalMethods} guarded method(s) clean, {totalViolations} violation(s).");
        foreach (HotPathMethodReport r in reports)
        {
            if (r.Violations.Count == 0)
                continue;

            foreach (HotPathViolation v in r.Violations)
            {
                Console.WriteLine($"  [FAIL] {v.TypeName}::{v.MethodName} @ IL_{v.IlOffset:X4} [{v.RuleId}] {v.Detail}");
                if (isGitHubActions)
                {
                    Console.WriteLine($"::error title=HotPath {v.RuleId} ({v.TypeName}::{v.MethodName})::{EscapeGitHubAnnotation($"IL_{v.IlOffset:X4}: {v.Detail}")}");
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(markdownSummaryPath))
        {
            string md = HotPathAuditor.BuildMarkdownReport(reports, targetLabel);
            File.AppendAllText(markdownSummaryPath, md + Environment.NewLine, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        return totalViolations > 0 ? 1 : 0;
    }

    private static int RunHotspotScan(string[] args)
    {
        string? modsDir = null;
        string? contractsPath = null;
        string? modFilterRaw = null;
        string? markdownSummaryPath = null;
        int topN = 40;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--scan-hotspots":
                    break;
                case "--mods-dir" when i + 1 < args.Length:
                    modsDir = args[++i];
                    break;
                case "--contracts" when i + 1 < args.Length:
                    contractsPath = args[++i];
                    break;
                case "--mod" when i + 1 < args.Length:
                    modFilterRaw = args[++i];
                    break;
                case "--top" when i + 1 < args.Length && int.TryParse(args[i + 1], out int parsedTop) && parsedTop > 0:
                    topN = parsedTop;
                    i++;
                    break;
                case "--markdown-summary" when i + 1 < args.Length:
                    markdownSummaryPath = args[++i];
                    break;
                default:
                    Console.Error.WriteLine($"Unknown or incomplete argument for --scan-hotspots: {args[i]}");
                    return 2;
            }
        }

        if (string.IsNullOrWhiteSpace(modsDir) || !Directory.Exists(modsDir))
        {
            Console.Error.WriteLine("Usage: ModContractVerifier --scan-hotspots --mods-dir <dir> [--contracts <contracts.json>] [--mod <list>] [--top <N>] [--markdown-summary <file>]");
            return 2;
        }

        ContractManifest? manifest = null;
        if (!string.IsNullOrWhiteSpace(contractsPath) && File.Exists(contractsPath))
        {
            manifest = JsonSerializer.Deserialize<ContractManifest>(File.ReadAllText(contractsPath), JsonOptions);
        }

        HashSet<(string TypeName, string MethodName)> hookedIndex = HotspotScanner.BuildHookedMethodIndex(manifest);

        HashSet<string>? modFilter = null;
        if (!string.IsNullOrWhiteSpace(modFilterRaw))
        {
            modFilter = new HashSet<string>(
                modFilterRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                StringComparer.OrdinalIgnoreCase);
        }

        Dictionary<string, TmodHeaderInfo> discovered = DiscoverTmods(modsDir);
        List<ModHotspotSummary> summaries = new();
        List<HotspotFinding> allFindings = new();

        foreach (TmodHeaderInfo header in discovered.Values.OrderBy(h => h.ModName, StringComparer.OrdinalIgnoreCase))
        {
            if (modFilter != null && !modFilter.Contains(header.ModName))
                continue;

            try
            {
                using LoadedTmod loaded = TmodReader.LoadAssemblies(header.FilePath);
                var (summary, findings) = HotspotScanner.ScanMod(loaded.ModName, loaded.ModVersion, loaded.Assemblies, hookedIndex);
                summaries.Add(summary);
                allFindings.AddRange(findings);
                Console.WriteLine($"[SCAN] {summary.ModName} v{summary.ModVersion}: {summary.HotMethodsScanned} hot methods, {summary.UnhookedHotspots} unhooked hotspot(s), {summary.AlreadyHookedHotspots} already hooked");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[WARN] Could not scan '{header.ModName}': {ex.Message}");
            }
        }

        if (summaries.Count == 0)
        {
            Console.Error.WriteLine("ERROR: Zero target mods were scanned.");
            return 1;
        }

        List<HotspotFinding> topUnhooked = allFindings
            .Where(f => !f.AlreadyHooked)
            .OrderByDescending(f => f.Score)
            .Take(Math.Min(topN, 15))
            .ToList();

        Console.WriteLine();
        Console.WriteLine($"Top {topUnhooked.Count} Unoptimized Hotspots:");
        for (int i = 0; i < topUnhooked.Count; i++)
        {
            HotspotFinding f = topUnhooked[i];
            Console.WriteLine($"  {i + 1,2}. [{f.Score,3}] {f.ModName} :: {f.TypeName}::{f.MethodName}  ({string.Join("; ", f.Signals)})");
        }

        if (!string.IsNullOrWhiteSpace(markdownSummaryPath))
        {
            string md = HotspotScanner.BuildMarkdownReport(summaries, allFindings, topN);
            File.AppendAllText(markdownSummaryPath, md + Environment.NewLine, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        return 0;
    }
}
