using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using RustToDust.ArenaBench.League;
using RustToDust.ArenaBots;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBench.Submission
{
    public sealed class BotAuditViolationException : InvalidOperationException
    {
        public BotAuditViolationException(IReadOnlyList<string> violations)
            : base($"Bot submission failed security/FoW audit ({violations.Count} violation(s)): {string.Join("; ", violations)}")
        {
            Violations = violations;
        }

        public IReadOnlyList<string> Violations { get; }
    }

    public static class BotSourceAuditor
    {
        private static readonly Regex UnicodeEscapePattern = new(
            @"\\u([0-9a-fA-F]{4})|\\U([0-9a-fA-F]{8})",
            RegexOptions.CultureInvariant);

        private static readonly (string Name, Regex Pattern)[] ForbiddenSourceRules =
        {
            ("MatchState", new Regex(@"\bMatchState\b", RegexOptions.CultureInvariant)),
            ("ArenaSession", new Regex(@"\bArenaSession\b", RegexOptions.CultureInvariant)),
            ("Box3DSoaWorld", new Regex(@"\bBox3DSoaWorld\b", RegexOptions.CultureInvariant)),
            ("ContenderState", new Regex(@"\bContenderState\b", RegexOptions.CultureInvariant)),
            ("System.Reflection", new Regex(@"System\.Reflection", RegexOptions.CultureInvariant)),
            ("System.Runtime.CompilerServices.Unsafe", new Regex(@"System\.Runtime\.CompilerServices\.Unsafe|\bUnsafe\.", RegexOptions.CultureInvariant)),
            ("System.Runtime.Loader", new Regex(@"System\.Runtime\.Loader|\bAssemblyLoadContext\b", RegexOptions.CultureInvariant)),
            ("System.IO", new Regex(@"\bSystem\.IO\b|\bFile\.\w+|\bDirectory\.\w+|\bFileStream\b|\bStreamReader\b|\bStreamWriter\b|\bFileInfo\b|\bDirectoryInfo\b|\bBinaryReader\b|\bBinaryWriter\b|\bMemoryMappedFile\b", RegexOptions.CultureInvariant)),
            ("System.Net", new Regex(@"\bSystem\.Net\b|\bHttpClient\b|\bWebClient\b|\bSocket\b", RegexOptions.CultureInvariant)),
            ("System.Diagnostics.Process", new Regex(@"System\.Diagnostics\.Process|\bProcess\.Start\b|\bProcessStartInfo\b", RegexOptions.CultureInvariant)),
            ("Native Interop (DllImport/LibraryImport/UnmanagedCallersOnly/Marshal)", new Regex(@"\bDllImport\b|\bLibraryImport\b|\bUnmanagedCallersOnly\b|\bSystem\.Runtime\.InteropServices\b|\bMarshal\.", RegexOptions.CultureInvariant)),
            ("unsafe code / pointers", new Regex(@"\bunsafe\b|\bfixed\s*\(", RegexOptions.CultureInvariant)),
            ("AppDomain / Environment / Microsoft.Win32", new Regex(@"\bAppDomain\b|\bEnvironment\.\w+|\bMicrosoft\.Win32\b", RegexOptions.CultureInvariant))
        };

        private static readonly HashSet<string> ForbiddenAssemblyRefs = new(StringComparer.OrdinalIgnoreCase)
        {
            "RustToDust.Ymir",
            "Ymir.Box3D",
            "RustToDust.Net",
            "RustToDust.Server",
            "RustToDust.Directory",
            "RustToDust.ArenaBench",
            "System.Net.Http",
            "System.Net.Sockets",
            "System.Net.Primitives",
            "System.Net.Requests",
            "System.Net.WebClient",
            "System.Diagnostics.Process",
            "System.IO.FileSystem",
            "System.IO.FileSystem.Watcher",
            "System.IO.MemoryMappedFiles",
            "System.IO.Pipes",
            "Microsoft.Win32.Registry"
        };

        private static readonly string[] ForbiddenTypeRefPrefixes =
        {
            "RustToDust.Core.MatchState",
            "RustToDust.Core.ContenderState",
            "RustToDust.Ymir.",
            "Ymir.",
            "RustToDust.Net.",
            "RustToDust.Server.",
            "RustToDust.Directory.",
            "RustToDust.ArenaBench.",
            "System.Reflection.",
            "System.Runtime.CompilerServices.Unsafe",
            "System.Runtime.InteropServices.",
            "System.Runtime.Loader.",
            "System.IO.",
            "System.Net.",
            "System.Diagnostics.Process",
            "System.Environment",
            "System.AppDomain",
            "System.Security.UnverifiableCodeAttribute",
            "Microsoft.Win32."
        };

        private static readonly HashSet<string> AllowedReflectionMetadataAttributes = new(StringComparer.Ordinal)
        {
            "System.Reflection.AssemblyCompanyAttribute",
            "System.Reflection.AssemblyConfigurationAttribute",
            "System.Reflection.AssemblyCopyrightAttribute",
            "System.Reflection.AssemblyDescriptionAttribute",
            "System.Reflection.AssemblyFileVersionAttribute",
            "System.Reflection.AssemblyInformationalVersionAttribute",
            "System.Reflection.AssemblyMetadataAttribute",
            "System.Reflection.AssemblyProductAttribute",
            "System.Reflection.AssemblyTitleAttribute",
            "System.Reflection.AssemblyTrademarkAttribute",
            "System.Reflection.AssemblyVersionAttribute",
            // Emitted automatically by C# for `in` / `out` / optional parameters (e.g. `in BotObservation`)
            "System.Runtime.InteropServices.InAttribute",
            "System.Runtime.InteropServices.OutAttribute",
            "System.Runtime.InteropServices.OptionalAttribute"
        };

        private static readonly HashSet<string> ForbiddenCustomAttributes = new(StringComparer.Ordinal)
        {
            "System.Security.UnverifiableCodeAttribute",
            "System.Runtime.InteropServices.DllImportAttribute",
            "System.Runtime.InteropServices.LibraryImportAttribute",
            "System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute"
        };

        /// <summary>
        /// Decodes C# \uXXXX and \UXXXXXXXX identifier escape sequences so obfuscated
        /// identifiers like System.\u0049O.StreamReader cannot bypass source auditing.
        /// </summary>
        public static string NormalizeCSharpUnicodeEscapes(string sourceText)
        {
            if (string.IsNullOrEmpty(sourceText) || !sourceText.Contains('\\'))
            {
                return sourceText;
            }

            return UnicodeEscapePattern.Replace(sourceText, static match =>
            {
                string hex = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
                if (int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int codePoint) &&
                    codePoint >= 0 && codePoint <= 0x10FFFF &&
                    (codePoint < 0xD800 || codePoint > 0xDFFF))
                {
                    return char.ConvertFromUtf32(codePoint);
                }
                return match.Value;
            });
        }

        public static IReadOnlyList<string> InspectSourceText(string sourceText)
        {
            var violations = new List<string>();
            if (string.IsNullOrWhiteSpace(sourceText))
            {
                violations.Add("Source file is empty.");
                return violations;
            }

            string normalized = NormalizeCSharpUnicodeEscapes(sourceText);
            foreach (var (name, pattern) in ForbiddenSourceRules)
            {
                if (pattern.IsMatch(sourceText) || pattern.IsMatch(normalized))
                {
                    violations.Add($"Forbidden API/symbol detected: {name}");
                }
            }
            return violations;
        }

        public static void AuditSourceText(string sourceText)
        {
            var violations = InspectSourceText(sourceText);
            if (violations.Count > 0)
            {
                throw new BotAuditViolationException(violations);
            }
        }

        public static IReadOnlyList<string> InspectAssembly(string dllPath)
        {
            var violations = new List<string>();
            if (!File.Exists(dllPath))
            {
                violations.Add($"Assembly not found: '{dllPath}'.");
                return violations;
            }

            using var stream = File.OpenRead(dllPath);
            using var peReader = new PEReader(stream);
            if (!peReader.HasMetadata)
            {
                violations.Add("File is not a valid managed .NET assembly.");
                return violations;
            }

            var reader = peReader.GetMetadataReader();
            var sigProvider = new PointerDetectingTypeProvider();

            // 1. Assembly references
            foreach (var handle in reader.AssemblyReferences)
            {
                var aref = reader.GetAssemblyReference(handle);
                string refName = reader.GetString(aref.Name);
                if (ForbiddenAssemblyRefs.Contains(refName))
                {
                    violations.Add($"Forbidden assembly reference: '{refName}'.");
                }
            }

            // 2. Type references (broad namespace & internal engine type blocks)
            foreach (var handle in reader.TypeReferences)
            {
                var tref = reader.GetTypeReference(handle);
                string fullName = FormatTypeRefName(reader, tref);
                if (AllowedReflectionMetadataAttributes.Contains(fullName))
                {
                    continue;
                }

                for (int i = 0; i < ForbiddenTypeRefPrefixes.Length; i++)
                {
                    if (fullName.StartsWith(ForbiddenTypeRefPrefixes[i], StringComparison.Ordinal))
                    {
                        violations.Add($"Forbidden type reference: '{fullName}'.");
                        break;
                    }
                }
            }

            // 3. Custom attributes (UnverifiableCode, DllImport, LibraryImport, UnmanagedCallersOnly)
            foreach (var caHandle in reader.CustomAttributes)
            {
                var ca = reader.GetCustomAttribute(caHandle);
                string attrTypeName = ResolveAttributeTypeName(reader, ca.Constructor);
                if (!string.IsNullOrEmpty(attrTypeName) && ForbiddenCustomAttributes.Contains(attrTypeName))
                {
                    violations.Add($"Forbidden custom attribute: '{attrTypeName}'.");
                }
            }

            // 4. Method definitions: P/Invoke flags, MethodImport table, and pointer/fn-pointer signatures
            foreach (var methodHandle in reader.MethodDefinitions)
            {
                var mdef = reader.GetMethodDefinition(methodHandle);
                string methodName = reader.GetString(mdef.Name);
                if ((mdef.Attributes & MethodAttributes.PinvokeImpl) != 0)
                {
                    violations.Add($"Forbidden P/Invoke method definition: '{methodName}'.");
                }
                else
                {
                    var import = mdef.GetImport();
                    if (!import.Name.IsNil)
                    {
                        violations.Add($"Forbidden native MethodImport on '{methodName}'.");
                    }
                }

                if (MethodSignatureContainsPointer(reader, mdef.Signature, sigProvider))
                {
                    violations.Add($"Forbidden pointer/function-pointer signature in method '{methodName}'.");
                }
            }

            // 5. Field definitions: pointer/function-pointer field types
            foreach (var fieldHandle in reader.FieldDefinitions)
            {
                var fdef = reader.GetFieldDefinition(fieldHandle);
                string fieldName = reader.GetString(fdef.Name);
                try
                {
                    if (fdef.DecodeSignature(sigProvider, genericContext: null))
                    {
                        violations.Add($"Forbidden pointer/function-pointer type on field '{fieldName}'.");
                    }
                }
                catch (BadImageFormatException)
                {
                    violations.Add($"Unverifiable or malformed field signature on '{fieldName}'.");
                }
            }

            // 6. Standalone signatures: catches unsafe local pointer variables (int* p) and calli function pointers
            int standaloneSigCount = reader.GetTableRowCount(TableIndex.StandAloneSig);
            for (int row = 1; row <= standaloneSigCount; row++)
            {
                var sigHandle = MetadataTokens.StandaloneSignatureHandle(row);
                var ssig = reader.GetStandaloneSignature(sigHandle);
                var kind = ssig.GetKind();
                try
                {
                    if (kind == StandaloneSignatureKind.LocalVariables)
                    {
                        var locals = ssig.DecodeLocalSignature(sigProvider, genericContext: null);
                        for (int i = 0; i < locals.Length; i++)
                        {
                            if (locals[i])
                            {
                                violations.Add("Forbidden unsafe pointer/function-pointer local variable detected in IL metadata.");
                                break;
                            }
                        }
                    }
                    else if (kind == StandaloneSignatureKind.Method)
                    {
                        var msig = ssig.DecodeMethodSignature(sigProvider, genericContext: null);
                        if (msig.ReturnType || AnyTrue(msig.ParameterTypes))
                        {
                            violations.Add("Forbidden pointer/function-pointer standalone method signature (calli) detected.");
                        }
                    }
                }
                catch (BadImageFormatException)
                {
                    violations.Add("Unverifiable or malformed standalone signature detected in assembly.");
                }
            }

            return violations;
        }

        public static void AuditAssembly(string dllPath)
        {
            var violations = InspectAssembly(dllPath);
            if (violations.Count > 0)
            {
                throw new BotAuditViolationException(violations);
            }
        }

        private static bool MethodSignatureContainsPointer(
            MetadataReader reader,
            BlobHandle signatureHandle,
            PointerDetectingTypeProvider provider)
        {
            try
            {
                var blob = reader.GetBlobReader(signatureHandle);
                var decoder = new SignatureDecoder<bool, object?>(provider, reader, genericContext: null);
                var sig = decoder.DecodeMethodSignature(ref blob);
                return sig.ReturnType || AnyTrue(sig.ParameterTypes);
            }
            catch (BadImageFormatException)
            {
                return true;
            }
        }

        private static bool AnyTrue(ImmutableArray<bool> items)
        {
            for (int i = 0; i < items.Length; i++)
            {
                if (items[i]) return true;
            }
            return false;
        }

        private static string FormatTypeRefName(MetadataReader reader, TypeReference tref)
        {
            string ns = reader.GetString(tref.Namespace);
            string name = reader.GetString(tref.Name);
            return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
        }

        private static string ResolveAttributeTypeName(MetadataReader reader, EntityHandle ctorHandle)
        {
            if (ctorHandle.Kind == HandleKind.MemberReference)
            {
                var mref = reader.GetMemberReference((MemberReferenceHandle)ctorHandle);
                if (mref.Parent.Kind == HandleKind.TypeReference)
                {
                    return FormatTypeRefName(reader, reader.GetTypeReference((TypeReferenceHandle)mref.Parent));
                }
                if (mref.Parent.Kind == HandleKind.TypeDefinition)
                {
                    var tdef = reader.GetTypeDefinition((TypeDefinitionHandle)mref.Parent);
                    string ns = reader.GetString(tdef.Namespace);
                    string name = reader.GetString(tdef.Name);
                    return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
                }
            }
            else if (ctorHandle.Kind == HandleKind.MethodDefinition)
            {
                var mdef = reader.GetMethodDefinition((MethodDefinitionHandle)ctorHandle);
                var tdef = reader.GetTypeDefinition(mdef.GetDeclaringType());
                string ns = reader.GetString(tdef.Namespace);
                string name = reader.GetString(tdef.Name);
                return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
            }
            return string.Empty;
        }

        private sealed class PointerDetectingTypeProvider : ISignatureTypeProvider<bool, object?>
        {
            public bool GetArrayType(bool elementType, ArrayShape shape) => elementType;
            public bool GetByReferenceType(bool elementType) => elementType;
            public bool GetFunctionPointerType(MethodSignature<bool> signature) => true;
            public bool GetGenericInstantiation(bool genericType, ImmutableArray<bool> typeArguments) => genericType || AnyTrue(typeArguments);
            public bool GetGenericMethodParameter(object? genericContext, int index) => false;
            public bool GetGenericTypeParameter(object? genericContext, int index) => false;
            public bool GetModifiedType(bool modifier, bool unmodifiedType, bool isRequired) => modifier || unmodifiedType;
            public bool GetPinnedType(bool elementType) => elementType;
            public bool GetPointerType(bool elementType) => true;
            public bool GetPrimitiveType(PrimitiveTypeCode typeCode) => false;
            public bool GetSZArrayType(bool elementType) => elementType;
            public bool GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => false;
            public bool GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => false;
            public bool GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
            {
                var spec = reader.GetTypeSpecification(handle);
                return spec.DecodeSignature(this, genericContext);
            }
        }
    }

    public static class FrozenAnchorRoster
    {
        public static readonly IReadOnlyList<string> DefaultAnchorIds = new[]
        {
            BotRegistry.BaselineBotId,
            "simple_tuned",
            "utility__kite_sniper",
            "goap__flank_ambush",
            "bt__zone_controller"
        };
    }

    public sealed record SubmissionOptions(
        BenchmarkTrack Track,
        string? BrainCsPath,
        string? BrainDllPath,
        string? BotIdOverride = null,
        BenchmarkSuite Suite = BenchmarkSuite.Eval,
        TournamentMode Mode = TournamentMode.Ffa,
        MapSelection Map = MapSelection.Both,
        bool WithDrop = false,
        int Mirrors = 2,
        float MaxSeconds = 320f,
        int Threads = 0,
        double CpuBudgetMs = 0.25,
        string? OutputDir = null);

    public static class PublicBenchmarkRunner
    {
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        private static readonly JsonSerializerOptions PrettyJson = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter() }
        };

        public static BenchmarkSubmissionReport SubmitAndEvaluate(SubmissionOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            bool hasCs = !string.IsNullOrWhiteSpace(options.BrainCsPath);
            bool hasDll = !string.IsNullOrWhiteSpace(options.BrainDllPath);
            if (hasCs == hasDll)
            {
                throw new ArgumentException("Specify exactly one of --brain-cs or --brain-dll.");
            }

            string sourcePath = Path.GetFullPath(hasCs ? options.BrainCsPath! : options.BrainDllPath!);
            if (!File.Exists(sourcePath))
            {
                throw new FileNotFoundException($"Submission source not found: '{sourcePath}'.", sourcePath);
            }

            string sourceSha256 = ComputeSha256Hex(sourcePath);
            string? tempBuildDir = null;
            WeakReference? alcWeakRef = null;

            try
            {
                string dllToLoad;
                if (hasCs)
                {
                    string sourceText = File.ReadAllText(sourcePath, Encoding.UTF8);
                    BotSourceAuditor.AuditSourceText(sourceText);
                    (dllToLoad, tempBuildDir) = CompileSingleFileSubmission(sourcePath);
                }
                else
                {
                    dllToLoad = sourcePath;
                }

                BotSourceAuditor.AuditAssembly(dllToLoad);

                var (report, weakRef) = ExecuteInIsolatedContext(
                    options,
                    dllToLoad,
                    sourcePath,
                    hasCs,
                    sourceSha256);
                alcWeakRef = weakRef;
                return report;
            }
            finally
            {
                if (alcWeakRef is not null)
                {
                    for (int i = 0; i < 6 && alcWeakRef.IsAlive; i++)
                    {
                        GC.Collect();
                        GC.WaitForPendingFinalizers();
                        GC.Collect();
                    }
                }

                if (!string.IsNullOrEmpty(tempBuildDir) && Directory.Exists(tempBuildDir))
                {
                    for (int attempt = 0; attempt < 6 && Directory.Exists(tempBuildDir); attempt++)
                    {
                        try
                        {
                            Directory.Delete(tempBuildDir, recursive: true);
                            break;
                        }
                        catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 5)
                        {
                            GC.Collect();
                            GC.WaitForPendingFinalizers();
                            Thread.Sleep(25);
                        }
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static (BenchmarkSubmissionReport Report, WeakReference AlcWeakRef) ExecuteInIsolatedContext(
            SubmissionOptions options,
            string dllToLoad,
            string sourcePath,
            bool hasCs,
            string sourceSha256)
        {
            var loadContext = new IsolatedBotLoadContext(dllToLoad);
            var weakRef = new WeakReference(loadContext, trackResurrection: true);
            try
            {
                Assembly asm;
                using (var dllBytes = new MemoryStream(File.ReadAllBytes(dllToLoad)))
                {
                    asm = loadContext.LoadFromStream(dllBytes);
                }

                Type brainType = ResolveSingleBrainType(asm);
                IBotBrain probe = (IBotBrain)Activator.CreateInstance(brainType)!;
                string resolvedBotId = !string.IsNullOrWhiteSpace(options.BotIdOverride)
                    ? options.BotIdOverride!
                    : probe.Id;

                if (!BotRegistry.IsValidBotId(resolvedBotId))
                {
                    throw new ArgumentException(
                        $"Submission botId '{resolvedBotId}' is invalid; must match ^[a-z0-9_]+$.");
                }

                foreach (string anchorId in FrozenAnchorRoster.DefaultAnchorIds)
                {
                    if (string.Equals(resolvedBotId, anchorId, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            $"Submission botId '{resolvedBotId}' collides with frozen anchor bot '{anchorId}'. Choose a unique --bot-id.");
                    }
                }

                var competitors = new List<string>(FrozenAnchorRoster.DefaultAnchorIds.Count + 1) { resolvedBotId };
                competitors.AddRange(FrozenAnchorRoster.DefaultAnchorIds);

                string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                string submissionId = $"sub_{options.Track.ToString().ToLowerInvariant()}_{resolvedBotId}_{stamp}";
                string outDir = !string.IsNullOrWhiteSpace(options.OutputDir)
                    ? Path.GetFullPath(options.OutputDir!)
                    : Path.Combine(Path.GetTempPath(), "RustToDust", "ArenaBench", "Submissions", submissionId);
                Directory.CreateDirectory(outDir);

                string runJsonPath = Path.Combine(outDir, "benchmark_run.json");
                string ndjsonPath = Path.Combine(outDir, "matches.ndjson");

                var benchOptions = new ArenaBenchOptions
                {
                    Suite = options.Suite,
                    Mode = options.Mode,
                    Map = options.Map,
                    WithDrop = options.WithDrop,
                    Mirrors = Math.Max(1, options.Mirrors),
                    MaxSeconds = options.MaxSeconds,
                    Threads = options.Threads > 0 ? options.Threads : Environment.ProcessorCount,
                    StrictCpu = true,
                    CpuBudgetMs = options.CpuBudgetMs,
                    WriteJsonArtifact = true,
                    OutputJsonPath = runJsonPath,
                    TelemetryNdjsonPath = ndjsonPath,
                    RunId = submissionId
                };

                var metaOverrides = new Dictionary<string, (string Arch, string Strat)>(StringComparer.Ordinal)
                {
                    [resolvedBotId] = ("external_submission", options.Track.ToString().ToLowerInvariant())
                };

                var runResult = ArenaBenchRunner.Run(
                    benchOptions,
                    explicitBotIds: competitors,
                    customBrainFactory: id => string.Equals(id, resolvedBotId, StringComparison.Ordinal)
                        ? (IBotBrain)Activator.CreateInstance(brainType)!
                        : BotRegistry.Create(id),
                    botMetaOverrides: metaOverrides);

                LeaderboardEntry? subEntry = null;
                for (int i = 0; i < runResult.Leaderboard.Count; i++)
                {
                    if (string.Equals(runResult.Leaderboard[i].BotId, resolvedBotId, StringComparison.Ordinal))
                    {
                        subEntry = runResult.Leaderboard[i];
                        break;
                    }
                }

                if (subEntry is null)
                {
                    throw new InvalidOperationException($"Submission '{resolvedBotId}' missing from leaderboard.");
                }

                string reportJsonPath = Path.Combine(outDir, "submission_report.json");
                string cardMdPath = Path.Combine(outDir, "submission_card.md");

                var report = new BenchmarkSubmissionReport(
                    SubmissionId: submissionId,
                    BotId: resolvedBotId,
                    Track: options.Track,
                    SourcePath: sourcePath,
                    SourceKind: hasCs ? "cs" : "dll",
                    SourceSha256: sourceSha256,
                    Suite: options.Suite.ToString().ToLowerInvariant(),
                    TimestampUtc: DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    Elo: subEntry.Elo,
                    Uncertainty95: subEntry.Uncertainty95,
                    Mu: subEntry.Mu,
                    Sigma: subEntry.Sigma,
                    ConservativeScore: subEntry.ConservativeScore,
                    Rank: subEntry.Rank,
                    TotalCompetitors: runResult.Leaderboard.Count,
                    WinPct: subEntry.WinPct,
                    Top3Pct: subEntry.Top3Pct,
                    KillsPerMatch: subEntry.KillsPerMatch,
                    AvgDamageDealt: subEntry.AvgDamageDealt,
                    AvgDamageTaken: subEntry.AvgDamageTaken,
                    AvgHeatStalls: subEntry.AvgHeatStalls,
                    AvgSalvagePickups: subEntry.AvgSalvagePickups,
                    RingDeathPct: subEntry.RingDeathPct,
                    AvgEngagementRangeM: subEntry.AvgEngagementRangeM,
                    AvgCpuMsPerTick: subEntry.AvgCpuMsPerTick,
                    MaxTickMs: subEntry.MaxTickMs,
                    Disqualified: subEntry.Disqualified,
                    Status: subEntry.Status,
                    AnchorBots: FrozenAnchorRoster.DefaultAnchorIds,
                    JsonPath: reportJsonPath,
                    MarkdownPath: cardMdPath,
                    TelemetryNdjsonPath: runResult.TelemetryNdjsonPath);

                File.WriteAllText(reportJsonPath, JsonSerializer.Serialize(report, PrettyJson), Utf8NoBom);
                File.WriteAllText(cardMdPath, FormatSubmissionCardMarkdown(report, runResult), Utf8NoBom);

                return (report, weakRef);
            }
            finally
            {
                loadContext.Unload();
            }
        }

        public static string FormatSubmissionCardMarkdown(BenchmarkSubmissionReport report, BenchmarkRunResult runResult)
        {
            var sb = new StringBuilder(2048);
            sb.AppendLine($"# ArenaBench Public Submission Card — `{report.BotId}`");
            sb.AppendLine();
            sb.AppendLine($"- **Submission ID:** `{report.SubmissionId}`");
            sb.AppendLine($"- **Track:** `{report.Track}` | **Suite:** `{report.Suite}` | **Strict CPU:** `true`");
            sb.AppendLine($"- **Source:** `{Path.GetFileName(report.SourcePath)}` (`{report.SourceKind}`, sha256 `{report.SourceSha256[..16]}...`)");
            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "- **Result:** Rank **#{0}/{1}** | **Elo:** `{2:F1} (±{3:F1})` | **Cons(u-3s):** `{4:F2}` | **CPU:** `{5:F4} ms/tick` (`{6}`)",
                report.Rank,
                report.TotalCompetitors,
                report.Elo,
                report.Uncertainty95,
                report.ConservativeScore,
                report.AvgCpuMsPerTick,
                report.Status));
            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "- **Combat Telemetry:** Win `{0:F1}%` | Top3 `{1:F1}%` | Kills/M `{2:F2}` | DmgDealt `{3:F1}` | DmgTaken `{4:F1}` | Stalls `{5:F2}` | Pickups `{6:F2}` | RingD `{7:F1}%` | EngRange `{8:F1}m`",
                report.WinPct,
                report.Top3Pct,
                report.KillsPerMatch,
                report.AvgDamageDealt,
                report.AvgDamageTaken,
                report.AvgHeatStalls,
                report.AvgSalvagePickups,
                report.RingDeathPct,
                report.AvgEngagementRangeM));
            sb.AppendLine();
            sb.AppendLine(BenchmarkReportWriter.FormatMarkdown(runResult));
            return sb.ToString();
        }

        private static (string DllPath, string TempDir) CompileSingleFileSubmission(string sourceCsPath)
        {
            string coreDllPath = typeof(IBotBrain).Assembly.Location;
            if (string.IsNullOrWhiteSpace(coreDllPath) || !File.Exists(coreDllPath))
            {
                throw new FileNotFoundException("Could not locate RustToDust.Core.dll for external bot compilation.");
            }

            string tempDir = Path.Combine(Path.GetTempPath(), "RustToDust", "ArenaBench", "SubmitBuild", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            string destCs = Path.Combine(tempDir, "SubmittedBot.cs");
            File.Copy(sourceCsPath, destCs, overwrite: true);

            string asmName = "SubmittedBot_" + Guid.NewGuid().ToString("N")[..8];
            string csprojPath = Path.Combine(tempDir, asmName + ".csproj");
            string csproj = $@"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>disable</ImplicitUsings>
    <AllowUnsafeBlocks>false</AllowUnsafeBlocks>
    <ProduceReferenceAssembly>false</ProduceReferenceAssembly>
    <CopyLocalLockFileAssemblies>false</CopyLocalLockFileAssemblies>
    <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
    <OutputPath>{EscapeXml(Path.Combine(tempDir, "out"))}\</OutputPath>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include=""RustToDust.Core"">
      <HintPath>{EscapeXml(coreDllPath)}</HintPath>
      <Private>false</Private>
    </Reference>
  </ItemGroup>
</Project>
";
            File.WriteAllText(csprojPath, csproj, Utf8NoBom);

            var psi = new ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = $"build \"{csprojPath}\" -c Release --nologo -v minimal",
                WorkingDirectory = tempDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start dotnet build for submission.");
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(60_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                throw new TimeoutException("External bot compilation timed out after 60s.");
            }
            string stdout = stdoutTask.GetAwaiter().GetResult();
            string stderr = stderrTask.GetAwaiter().GetResult();

            if (proc.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"External C# bot compilation failed (exit {proc.ExitCode}):\n{stdout}\n{stderr}".Trim());
            }

            string dllPath = Path.Combine(tempDir, "out", asmName + ".dll");
            if (!File.Exists(dllPath))
            {
                throw new FileNotFoundException($"Compiled submission DLL not found at '{dllPath}'.");
            }
            return (dllPath, tempDir);
        }

        private static Type ResolveSingleBrainType(Assembly asm)
        {
            var found = new List<Type>();
            foreach (Type t in asm.GetExportedTypes())
            {
                if (!t.IsAbstract && !t.IsInterface && typeof(IBotBrain).IsAssignableFrom(t))
                {
                    if (t.GetConstructor(Type.EmptyTypes) is not null)
                    {
                        found.Add(t);
                    }
                }
            }

            if (found.Count == 0)
            {
                throw new InvalidOperationException(
                    "Submitted assembly contains zero public parameterless IBotBrain implementations.");
            }
            if (found.Count > 1)
            {
                throw new InvalidOperationException(
                    $"Submitted assembly contains multiple IBotBrain types ({string.Join(", ", found.ConvertAll(x => x.Name))}). Export exactly one.");
            }
            return found[0];
        }

        private static string ComputeSha256Hex(string filePath)
        {
            using var stream = File.OpenRead(filePath);
            byte[] hash = SHA256.HashData(stream);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        private static string EscapeXml(string s) =>
            s.Replace("&", "&amp;", StringComparison.Ordinal)
             .Replace("<", "&lt;", StringComparison.Ordinal)
             .Replace(">", "&gt;", StringComparison.Ordinal)
             .Replace("\"", "&quot;", StringComparison.Ordinal);

        private sealed class IsolatedBotLoadContext : AssemblyLoadContext
        {
            private readonly AssemblyDependencyResolver _resolver;

            public IsolatedBotLoadContext(string mainAssemblyPath)
                : base(isCollectible: true)
            {
                _resolver = new AssemblyDependencyResolver(mainAssemblyPath);
            }

            protected override Assembly? Load(AssemblyName assemblyName)
            {
                if (string.Equals(assemblyName.Name, "RustToDust.Core", StringComparison.OrdinalIgnoreCase))
                {
                    return typeof(IBotBrain).Assembly;
                }
                string? path = _resolver.ResolveAssemblyToPath(assemblyName);
                return path is not null ? LoadFromAssemblyPath(path) : null;
            }
        }
    }
}
