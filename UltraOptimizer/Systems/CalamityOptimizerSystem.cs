using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Weak-referenced CalamityMod particle, metaball &amp; client-config optimizer (verified on CalamityMod v2.2.4+
    /// with full fallback for older Calamity builds):
    /// - Binds GeneralParticleHandler.activeParticles (v2.2.4+) or legacy particles.
    /// - Uses SafeCalamityParticleKiller&lt;T&gt; (Particle.Kill()) when available so Calamity's separate draw lists
    ///   (particlesToDraw / Pixelated / CustomShader) never retain ghost particles.
    /// - True static generic spawn-time gate on GeneralParticleHandler.SpawnParticle (3-arg v2.2.4 &amp; 1-arg legacy)
    ///   blocking off-screen and over-cap particles before they enter spawn queues or draw lists.
    /// - Discovers &amp; trims CalamityMod.Graphics.Metaballs static particle pools (order-preserving off-screen cull + cap).
    /// - Syncs CalamityClientConfig (ParticleLimit, Afterimages, ScreenshakePower, FancyBackgroundVisuals,
    ///   SunkenSeaBackgroundDistortion, TextEffects, TileTextureBlendingQuality) with per-member isolation and full restoration on unload/toggle-off.
    /// </summary>
    public class CalamityOptimizerSystem : ModSystem
    {
        private static ICalamityParticleKiller _safeParticleKiller;
        private static IParticlePoolTrimmer _legacyParticleTrimmer;
        private static IParticlePoolTrimmer[] _calamityMetaballPools = Array.Empty<IParticlePoolTrimmer>();
        private static int _metaballTrimCursor;
        private static Action<int> _scalArenaTrim;
        private static Action _scalArenaClear;

        private static object _calamityConfigInstance;
        private static MemberInfo _afterimagesMember;
        private static MemberInfo _particleLimitMember;
        private static MemberInfo _screenshakeMember;
        private static MemberInfo _fancyBgMember;
        private static MemberInfo _sunkenDistortMember;
        private static MemberInfo _textEffectsMember;
        private static MemberInfo _tileBlendMember;
        private static object _tileBlendDisableEnum;

        private static bool _origAfterimages;
        private static bool _hasOrigAfterimages;
        private static int _origParticleLimit;
        private static bool _hasOrigParticleLimit;
        private static object _origScreenshake;
        private static bool _hasOrigScreenshake;
        private static bool _origFancyBg;
        private static bool _hasOrigFancyBg;
        private static bool _origSunkenDistort;
        private static bool _hasOrigSunkenDistort;
        private static bool _origTextEffects;
        private static bool _hasOrigTextEffects;
        private static object _origTileBlend;
        private static bool _hasOrigTileBlend;

        private static int _lastAppliedParticleLimit = -1;
        private static bool _hasAppliedAfterimages;
        private static bool _lastAppliedAfterimagesState;
        private static bool _hasAppliedScreenshake;
        private static bool _lastAppliedScreenshakeState;
        private static bool _hasAppliedExtraVisuals;
        private static bool _lastAppliedExtraVisualsState;
        private static bool _hasAppliedTileBlend;
        private static bool _lastAppliedTileBlendDisabled;
        private static bool _lastBossState;

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ && ModLoader.HasMod("CalamityMod");
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();

            if (!ModLoader.TryGetMod("CalamityMod", out Mod calamity) || calamity.Code == null)
                return;

            Assembly calAsm = calamity.Code;

            SetupParticleOptimization(calAsm);
            SetupMetaballPools(calAsm);
            SetupScalArenaMetaballGate(calAsm);
            if (OptimizerCache.ShouldYieldPocketCalamityMetaballs)
                OptimizerCache.RecordMobilePerfAbort("PocketCalamityMetaballs");
            SetupCalamityClientConfig(calAsm);
        }

        private void SetupParticleOptimization(Assembly calAsm)
        {
            try
            {
                Type handlerType = calAsm.GetType("CalamityMod.Particles.GeneralParticleHandler");
                if (handlerType == null)
                    return;

                const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

                // CalamityMod v2.2.4+ uses 'activeParticles'; older builds used 'particles'
                FieldInfo activeField = handlerType.GetField("activeParticles", flags);
                MemberInfo particlesMember = (MemberInfo)activeField
                    ?? handlerType.GetProperty("activeParticles", flags)
                    ?? (MemberInfo)handlerType.GetField("particles", flags)
                    ?? handlerType.GetProperty("particles", flags);

                if (particlesMember == null)
                    return;

                string memberName = particlesMember.Name;
                Type memberType = ParticlePoolFactory.GetMemberType(particlesMember);
                bool isGenericList = memberType != null &&
                    memberType.IsGenericType &&
                    memberType.GetGenericTypeDefinition() == typeof(List<>);

                bool usedSafeKill = false;

                if (isGenericList)
                {
                    Type elemType = memberType.GetGenericArguments()[0];

                    MethodInfo killMethod = elemType.GetMethod(
                        "Kill",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                        null,
                        Type.EmptyTypes,
                        null);

                    if (killMethod != null)
                    {
                        Func<object> listGetter = ParticlePoolFactory.CompileStaticGetter(particlesMember);
                        if (listGetter != null)
                        {
                            Type killerType = typeof(SafeCalamityParticleKiller<>).MakeGenericType(elemType);
                            _safeParticleKiller = (ICalamityParticleKiller)Activator.CreateInstance(killerType, listGetter);
                            usedSafeKill = true;
                        }
                    }

                    if (!usedSafeKill)
                    {
                        _legacyParticleTrimmer = ParticlePoolFactory.TryCreateFromStaticMember(
                            handlerType, particlesMember, $"Calamity.{memberName}");
                    }
                }
                else
                {
                    _legacyParticleTrimmer = ParticlePoolFactory.TryCreateFromStaticMember(
                        handlerType, particlesMember, $"Calamity.{memberName}");
                }

                Mod.Logger.Info(
                    $"CalamityOpt: bound GeneralParticleHandler.{memberName} (safeKill={usedSafeKill}, preservesImportant=true).");
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"Calamity particle optimization skipped: {ex.Message}");
                _safeParticleKiller = null;
                _legacyParticleTrimmer = null;
            }
        }

        private void SetupMetaballPools(Assembly calAsm)
        {
            var pools = new List<IParticlePoolTrimmer>(20);
            try
            {
                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                Type[] types;
                try { types = calAsm.GetTypes(); }
                catch (ReflectionTypeLoadException ex)
                {
                    var valid = new List<Type>(ex.Types.Length);
                    for (int i = 0; i < ex.Types.Length; i++)
                        if (ex.Types[i] != null) valid.Add(ex.Types[i]);
                    types = valid.ToArray();
                }

                for (int i = 0; i < types.Length; i++)
                {
                    Type t = types[i];
                    if (t == null || t.IsAbstract || t.IsEnum || t.IsInterface)
                        continue;

                    string ns = t.Namespace ?? string.Empty;
                    if (!ns.StartsWith("CalamityMod.Graphics.Metaballs", StringComparison.Ordinal))
                        continue;

                    if (t.Name == "MetaballManager" || t.Name == "Metaball")
                        continue;

                    // Yield CalamitasMetaball & DoGDistortionMetaball to tML-Pocket's parallel BossEffects plugin when active
                    if (OptimizerCache.ShouldYieldPocketCalamityMetaballs &&
                        (t.Name == "CalamitasMetaball" || t.Name == "DoGDistortionMetaball"))
                    {
                        continue;
                    }

                    // ScalArenaMetaball has critical size <= 2f arena border wall bars; handled by dedicated arena-safe bridge.
                    if (t.Name == "ScalArenaMetaball")
                        continue;

                    MemberInfo pMember = (MemberInfo)t.GetProperty("Particles", sFlags)
                        ?? t.GetField("Particles", sFlags);

                    if (pMember == null)
                        continue;

                    Type mType = ParticlePoolFactory.GetMemberType(pMember);
                    if (mType == null || !mType.IsGenericType || mType.GetGenericTypeDefinition() != typeof(List<>))
                        continue;

                    var trimmer = ParticlePoolFactory.TryCreateFromStaticMember(t, pMember, $"CalamityMB.{t.Name}");
                    if (trimmer != null)
                        pools.Add(trimmer);
                }

                // Also bind instance-property Calamity metaballs (DragonsBreath*, PaintMetaball, etc.)
                // registered inside MetaballManager.metaballs
                Type mbMgrType = calAsm.GetType("CalamityMod.Graphics.Metaballs.MetaballManager");
                FieldInfo mbListField = mbMgrType?.GetField("metaballs", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (mbListField?.GetValue(null) is System.Collections.IList mbInstances)
                {
                    const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                    var seenStaticNames = new HashSet<string>(StringComparer.Ordinal);
                    for (int p = 0; p < pools.Count; p++)
                        seenStaticNames.Add(pools[p].PoolName);

                    for (int idx = 0; idx < mbInstances.Count; idx++)
                    {
                        object mbObj = mbInstances[idx];
                        if (mbObj == null)
                            continue;

                        Type mbType = mbObj.GetType();
                        string label = $"CalamityMB.{mbType.Name}";
                        if (seenStaticNames.Contains(label))
                            continue;

                        if (OptimizerCache.ShouldYieldPocketCalamityMetaballs &&
                            (mbType.Name == "CalamitasMetaball" || mbType.Name == "DoGDistortionMetaball"))
                        {
                            continue;
                        }

                        if (mbType.Name == "ScalArenaMetaball")
                            continue;

                        MemberInfo instMember = (MemberInfo)mbType.GetProperty("Particles", iFlags)
                            ?? mbType.GetField("Particles", iFlags);
                        if (instMember == null)
                            continue;

                        Type mType = ParticlePoolFactory.GetMemberType(instMember);
                        if (mType == null || !mType.IsGenericType || mType.GetGenericTypeDefinition() != typeof(List<>))
                            continue;

                        object captured = mbObj;
                        var instTrimmer = ParticlePoolFactory.TryCreateFromInstanceMember(() => captured, mbType, instMember, label);
                        if (instTrimmer != null)
                        {
                            pools.Add(instTrimmer);
                            seenStaticNames.Add(label);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityOpt metaball pool discovery skipped: {ex.Message}");
            }

            _calamityMetaballPools = pools.ToArray();
            if (_calamityMetaballPools.Length > 0)
                Mod.Logger.Info($"CalamityOpt: bound {_calamityMetaballPools.Length} Calamity Metaball particle pool(s).");
        }

        private void SetupScalArenaMetaballGate(Assembly calAsm)
        {
            try
            {
                Type scalType = calAsm.GetType("CalamityMod.Graphics.Metaballs.ScalArenaMetaball");
                if (scalType == null)
                    return;

                const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                MethodInfo spawnMethod = scalType.GetMethod(
                    "SpawnParticle",
                    sFlags,
                    null,
                    new[] { typeof(Vector2), typeof(Vector2), typeof(float) },
                    null);
                if (spawnMethod == null || spawnMethod.ReturnType == typeof(void))
                    return;

                MemberInfo particlesMember = (MemberInfo)scalType.GetProperty("Particles", sFlags)
                    ?? scalType.GetField("Particles", sFlags);
                if (particlesMember == null)
                    return;

                Type particleType = spawnMethod.ReturnType;
                Type bridgeType = typeof(ScalArenaMetaballBridge<>).MakeGenericType(particleType);
                MethodInfo initMethod = bridgeType.GetMethod("Initialize", BindingFlags.Static | BindingFlags.Public);
                MethodInfo onSpawnMethod = bridgeType.GetMethod("OnSpawnParticle", BindingFlags.Static | BindingFlags.Public);
                MethodInfo trimMethod = bridgeType.GetMethod("TrimSafe", BindingFlags.Static | BindingFlags.Public);
                MethodInfo clearMethod = bridgeType.GetMethod("Clear", BindingFlags.Static | BindingFlags.Public);

                if (initMethod == null || onSpawnMethod == null || trimMethod == null || clearMethod == null)
                    return;

                bool ok = (bool)initMethod.Invoke(null, new object[] { particlesMember });
                if (!ok)
                    return;

                Type origType = typeof(Func<,,,>).MakeGenericType(typeof(Vector2), typeof(Vector2), typeof(float), particleType);
                Type hookType = typeof(Func<,,,,>).MakeGenericType(origType, typeof(Vector2), typeof(Vector2), typeof(float), particleType);
                Delegate hookDel = Delegate.CreateDelegate(hookType, onSpawnMethod);
                MonoModHooks.Add(spawnMethod, hookDel);

                _scalArenaTrim = (Action<int>)Delegate.CreateDelegate(typeof(Action<int>), trimMethod);
                _scalArenaClear = (Action)Delegate.CreateDelegate(typeof(Action), clearMethod);
                Mod.Logger.Info("CalamityOpt: ScalArenaMetaball arena-wall-safe pre-spawn gate active (preserves size <= 2f walls).");
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityOpt ScalArenaMetaball gate skipped: {ex.Message}");
                _scalArenaTrim = null;
                _scalArenaClear = null;
            }
        }

        private void SetupCalamityClientConfig(Assembly calAsm)
        {
            try
            {
                Type cfgType = calAsm.GetType("CalamityMod.CalamityClientConfig")
                    ?? calAsm.GetType("CalamityMod.Configs.CalamityClientConfig");

                if (cfgType == null)
                    return;

                PropertyInfo instProp = cfgType.GetProperty("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                FieldInfo instField = cfgType.GetField("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                _calamityConfigInstance = instProp?.GetValue(null) ?? instField?.GetValue(null);

                if (_calamityConfigInstance == null)
                {
                    MethodInfo getInst = typeof(ModContent).GetMethod("GetInstance", BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);
                    _calamityConfigInstance = getInst?.MakeGenericMethod(cfgType).Invoke(null, null);
                }

                if (_calamityConfigInstance == null)
                    return;

                _afterimagesMember = FindMember(cfgType, "Afterimages");
                _particleLimitMember = FindMember(cfgType, "ParticleLimit");
                _screenshakeMember = FindMember(cfgType, "ScreenshakePower") ?? FindMember(cfgType, "Screenshake");
                _fancyBgMember = FindMember(cfgType, "FancyBackgroundVisuals");
                _sunkenDistortMember = FindMember(cfgType, "SunkenSeaBackgroundDistortion");
                _textEffectsMember = FindMember(cfgType, "TextEffects");
                _tileBlendMember = FindMember(cfgType, "TileTextureBlendingQuality");

                if (TryGetValue(_afterimagesMember, _calamityConfigInstance, out object aiVal) && aiVal is bool aiBool)
                {
                    _origAfterimages = aiBool;
                    _hasOrigAfterimages = true;
                }

                if (TryGetValue(_particleLimitMember, _calamityConfigInstance, out object plVal) && plVal is int plInt)
                {
                    _origParticleLimit = plInt;
                    _hasOrigParticleLimit = true;
                }

                if (TryGetValue(_screenshakeMember, _calamityConfigInstance, out object ssVal) && ssVal != null)
                {
                    _origScreenshake = ssVal;
                    _hasOrigScreenshake = true;
                }

                if (TryGetValue(_fancyBgMember, _calamityConfigInstance, out object fbVal) && fbVal is bool fbBool)
                {
                    _origFancyBg = fbBool;
                    _hasOrigFancyBg = true;
                }

                if (TryGetValue(_sunkenDistortMember, _calamityConfigInstance, out object sdVal) && sdVal is bool sdBool)
                {
                    _origSunkenDistort = sdBool;
                    _hasOrigSunkenDistort = true;
                }

                if (TryGetValue(_textEffectsMember, _calamityConfigInstance, out object teVal) && teVal is bool teBool)
                {
                    _origTextEffects = teBool;
                    _hasOrigTextEffects = true;
                }

                if (_tileBlendMember != null && TryGetValue(_tileBlendMember, _calamityConfigInstance, out object tbVal) && tbVal != null)
                {
                    Type tbEnumType = tbVal.GetType();
                    if (tbEnumType.IsEnum)
                    {
                        _origTileBlend = tbVal;
                        _hasOrigTileBlend = true;
                        _tileBlendDisableEnum = Enum.ToObject(tbEnumType, 0);
                    }
                }

                OptimizerCache.RegisterExternalConfigGuard(RestoreCalamityClientConfig, OnExternalConfigSaved);
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"CalamityClientConfig tuning skipped: {ex.Message}");
            }
        }

        private static int GetEffectiveCalamityCap()
        {
            if (OptimizerCache.ShouldBypassParticlesForCalmPC || OptimizerCache.IsMaximumParticles)
                return _hasOrigParticleLimit ? _origParticleLimit : Math.Max(OptimizerCache.MaxCalamityParticles, 500);

            return OptimizerCache.GetEffectiveCalamityParticleCap();
        }

        private static int GetEffectiveCalamityMetaballCap()
        {
            return OptimizerCache.GetEffectiveCalamityMetaballCap();
        }

        public override void PostUpdateEverything()
        {
            if (Main.dedServ || !OptimizerCache.ConfigLoaded)
                return;

            uint tick = Main.GameUpdateCount;

            bool bossChanged = _lastBossState != OptimizerCache.AnyBossAlive;
            _lastBossState = OptimizerCache.AnyBossAlive;

            if (_calamityConfigInstance != null && (bossChanged || tick % 30 == 11))
                SyncCalamityClientConfig();

            if (OptimizerCache.ShouldBypassParticlesForCalmPC || OptimizerCache.IsMaximumParticles)
                return;

            if (OptimizerCache.OptimizeCalamityParticles)
            {
                uint period = (OptimizerCache.AdaptiveStressActive || OptimizerCache.EffectiveIsUltraLow) ? 2u : (OptimizerCache.AnyBossAlive ? 4u : 12u);
                if (tick % period == 2 % period)
                {
                    int cap = GetEffectiveCalamityCap();
                    bool cull = OptimizerCache.CullOffscreenCalamityParticles;
                    float minX = OptimizerCache.DustMinX - 60f;
                    float maxX = OptimizerCache.DustMaxX + 60f;
                    float minY = OptimizerCache.DustMinY - 60f;
                    float maxY = OptimizerCache.DustMaxY + 60f;

                    if (_safeParticleKiller != null)
                        _safeParticleKiller.TrimWithKill(cap, cull, minX, maxX, minY, maxY);
                    else if (_legacyParticleTrimmer != null)
                        _legacyParticleTrimmer.Trim(cap, cull, minX, maxX, minY, maxY);
                }
            }

            // Spread 29-30 metaball pool trims in round-robin slices (5 pools/slice) so compaction never spikes 1% low
            uint mbSlicePeriod = (OptimizerCache.AnyBossAlive || OptimizerCache.AdaptiveStressActive || OptimizerCache.EffectiveIsUltraLow) ? 1u : 3u;
            if (OptimizerCache.OptimizeCalamityMetaballs && (mbSlicePeriod == 1u || tick % mbSlicePeriod == 1u))
            {
                int mbCap = GetEffectiveCalamityMetaballCap();
                int poolCount = _calamityMetaballPools.Length;
                bool wrapped = poolCount == 0;
                if (poolCount > 0)
                {
                    bool cull = OptimizerCache.CullOffscreenCalamityParticles;
                    float minX = OptimizerCache.DustMinX - 180f;
                    float maxX = OptimizerCache.DustMaxX + 180f;
                    float minY = OptimizerCache.DustMinY - 180f;
                    float maxY = OptimizerCache.DustMaxY + 180f;

                    const int poolsPerSlice = 5;
                    int cursor = _metaballTrimCursor;
                    if ((uint)cursor >= (uint)poolCount)
                        cursor = 0;

                    int steps = Math.Min(poolsPerSlice, poolCount);
                    for (int s = 0; s < steps; s++)
                    {
                        _calamityMetaballPools[cursor].Trim(mbCap, cull, minX, maxX, minY, maxY);
                        cursor++;
                        if (cursor >= poolCount)
                        {
                            cursor = 0;
                            wrapped = true;
                        }
                    }
                    _metaballTrimCursor = cursor;
                }

                if (wrapped)
                    _scalArenaTrim?.Invoke(mbCap);
            }
        }

        private static void SyncCalamityClientConfig()
        {
            if (OptimizerCache.ExternalConfigUiOpen)
                return;

            if (_particleLimitMember != null)
            {
                try
                {
                    if (OptimizerCache.OptimizeCalamityParticles && !OptimizerCache.ShouldBypassParticlesForCalmPC && !OptimizerCache.IsMaximumParticles)
                    {
                        int targetCap = GetEffectiveCalamityCap();
                        if (_hasOrigParticleLimit && targetCap > _origParticleLimit)
                            targetCap = _origParticleLimit;
                        if (targetCap != _lastAppliedParticleLimit)
                        {
                            SetValue(_particleLimitMember, _calamityConfigInstance, targetCap);
                            _lastAppliedParticleLimit = targetCap;
                        }
                    }
                    else if (_hasOrigParticleLimit && _lastAppliedParticleLimit != -1)
                    {
                        SetValue(_particleLimitMember, _calamityConfigInstance, _origParticleLimit);
                        _lastAppliedParticleLimit = -1;
                    }
                }
                catch
                {
                    _particleLimitMember = null;
                }
            }

            bool wantDisableAfterimages =
                OptimizerCache.EffectiveProjectileAfterimages == TrailAfterimageMode.Off &&
                !OptimizerCache.IsCalmFlagshipOrPC &&
                !OptimizerCache.PreserveVanillaVisuals;
            if (_afterimagesMember != null &&
                (!_hasAppliedAfterimages || wantDisableAfterimages != _lastAppliedAfterimagesState))
            {
                try
                {
                    if (wantDisableAfterimages)
                        SetValue(_afterimagesMember, _calamityConfigInstance, false);
                    else if (_hasOrigAfterimages)
                        SetValue(_afterimagesMember, _calamityConfigInstance, _origAfterimages);

                    _lastAppliedAfterimagesState = wantDisableAfterimages;
                    _hasAppliedAfterimages = true;
                }
                catch
                {
                    _afterimagesMember = null;
                }
            }

            bool wantDisableScreenshake = OptimizerCache.DisableCalamityScreenshake && !OptimizerCache.PreserveVanillaVisuals;
            if (_screenshakeMember != null &&
                (!_hasAppliedScreenshake || wantDisableScreenshake != _lastAppliedScreenshakeState))
            {
                try
                {
                    if (wantDisableScreenshake)
                    {
                        Type t = ParticlePoolFactory.GetMemberType(_screenshakeMember);
                        if (t == typeof(float))
                            SetValue(_screenshakeMember, _calamityConfigInstance, 0f);
                        else if (t == typeof(int))
                            SetValue(_screenshakeMember, _calamityConfigInstance, 0);
                        else if (t == typeof(bool))
                            SetValue(_screenshakeMember, _calamityConfigInstance, false);
                    }
                    else if (_hasOrigScreenshake)
                    {
                        SetValue(_screenshakeMember, _calamityConfigInstance, _origScreenshake);
                    }

                    _lastAppliedScreenshakeState = wantDisableScreenshake;
                    _hasAppliedScreenshake = true;
                }
                catch
                {
                    _screenshakeMember = null;
                }
            }

            bool wantDisableExtra = OptimizerCache.DisableCalamityExtraVisuals && !OptimizerCache.IsCalmFlagshipOrPC && !OptimizerCache.PreserveVanillaVisuals;
            if (!_hasAppliedExtraVisuals || wantDisableExtra != _lastAppliedExtraVisualsState)
            {
                // Preserve CalamityClientConfig.FancyBackgroundVisuals so DoG & boss cosmic backgrounds never turn dark.
                ApplyBoolMember(ref _sunkenDistortMember, _hasOrigSunkenDistort, _origSunkenDistort, wantDisableExtra);
                ApplyBoolMember(ref _textEffectsMember, _hasOrigTextEffects, _origTextEffects, wantDisableExtra);

                _lastAppliedExtraVisualsState = wantDisableExtra;
                _hasAppliedExtraVisuals = true;
            }

            if (_tileBlendMember != null && _tileBlendDisableEnum != null)
            {
                bool wantDisableTileBlend = wantDisableExtra &&
                    (OptimizerCache.EffectiveIsUltraLow ||
                     OptimizerCache.EffectiveIsMaxFps ||
                     ((OptimizerCache.AnyBossAlive || OptimizerCache.AdaptiveStressActive) &&
                      (OptimizerCache.IsHighDrawCallOverheadRenderer || OptimizerCache.IsFillRateSensitiveGpu || OptimizerCache.AdaptiveStressHeavy)));
                if (!_hasAppliedTileBlend || wantDisableTileBlend != _lastAppliedTileBlendDisabled)
                {
                    try
                    {
                        if (wantDisableTileBlend)
                            SetValue(_tileBlendMember, _calamityConfigInstance, _tileBlendDisableEnum);
                        else if (_hasOrigTileBlend && _origTileBlend != null)
                            SetValue(_tileBlendMember, _calamityConfigInstance, _origTileBlend);

                        _lastAppliedTileBlendDisabled = wantDisableTileBlend;
                        _hasAppliedTileBlend = true;
                    }
                    catch
                    {
                        _tileBlendMember = null;
                    }
                }
            }
        }

        private static void ApplyBoolMember(ref MemberInfo member, bool hasOrig, bool origVal, bool forceFalse)
        {
            if (member == null)
                return;

            try
            {
                if (forceFalse)
                    SetValue(member, _calamityConfigInstance, false);
                else if (hasOrig)
                    SetValue(member, _calamityConfigInstance, origVal);
            }
            catch
            {
                member = null;
            }
        }

        private static void RestoreCalamityClientConfig()
        {
            if (_calamityConfigInstance != null)
            {
                if (_hasAppliedAfterimages && _lastAppliedAfterimagesState && _hasOrigAfterimages && _afterimagesMember != null)
                {
                    try { SetValue(_afterimagesMember, _calamityConfigInstance, _origAfterimages); } catch { }
                }
                if (_lastAppliedParticleLimit != -1 && _hasOrigParticleLimit && _particleLimitMember != null)
                {
                    try { SetValue(_particleLimitMember, _calamityConfigInstance, _origParticleLimit); } catch { }
                }
                if (_hasAppliedScreenshake && _lastAppliedScreenshakeState && _hasOrigScreenshake && _screenshakeMember != null)
                {
                    try { SetValue(_screenshakeMember, _calamityConfigInstance, _origScreenshake); } catch { }
                }
                if (_hasAppliedExtraVisuals && _lastAppliedExtraVisualsState)
                {
                    if (_hasOrigFancyBg && _fancyBgMember != null)
                    {
                        try { SetValue(_fancyBgMember, _calamityConfigInstance, _origFancyBg); } catch { }
                    }
                    if (_hasOrigSunkenDistort && _sunkenDistortMember != null)
                    {
                        try { SetValue(_sunkenDistortMember, _calamityConfigInstance, _origSunkenDistort); } catch { }
                    }
                    if (_hasOrigTextEffects && _textEffectsMember != null)
                    {
                        try { SetValue(_textEffectsMember, _calamityConfigInstance, _origTextEffects); } catch { }
                    }
                }
                if (_hasAppliedTileBlend && _lastAppliedTileBlendDisabled && _hasOrigTileBlend && _origTileBlend != null && _tileBlendMember != null)
                {
                    try { SetValue(_tileBlendMember, _calamityConfigInstance, _origTileBlend); } catch { }
                }
            }

            _lastAppliedParticleLimit = -1;
            _hasAppliedAfterimages = false;
            _lastAppliedAfterimagesState = false;
            _hasAppliedScreenshake = false;
            _lastAppliedScreenshakeState = false;
            _hasAppliedExtraVisuals = false;
            _lastAppliedExtraVisualsState = false;
            _hasAppliedTileBlend = false;
            _lastAppliedTileBlendDisabled = false;
        }

        public override void OnWorldUnload()
        {
            RestoreCalamityClientConfig();
            _lastBossState = false;
            _metaballTrimCursor = 0;
        }

        public override void Unload()
        {
            RestoreCalamityClientConfig();

            _safeParticleKiller = null;
            _legacyParticleTrimmer = null;
            _calamityMetaballPools = Array.Empty<IParticlePoolTrimmer>();
            _metaballTrimCursor = 0;
            try { _scalArenaClear?.Invoke(); } catch { }
            _scalArenaTrim = null;
            _scalArenaClear = null;
            _calamityConfigInstance = null;
            _afterimagesMember = null;
            _particleLimitMember = null;
            _screenshakeMember = null;
            _fancyBgMember = null;
            _sunkenDistortMember = null;
            _textEffectsMember = null;
            _tileBlendMember = null;
            _tileBlendDisableEnum = null;
            _origScreenshake = null;
            _origTileBlend = null;
            _hasOrigAfterimages = false;
            _hasOrigParticleLimit = false;
            _hasOrigScreenshake = false;
            _hasOrigFancyBg = false;
            _hasOrigSunkenDistort = false;
            _hasOrigTextEffects = false;
            _hasOrigTileBlend = false;
            _lastAppliedParticleLimit = -1;
            _hasAppliedAfterimages = false;
            _hasAppliedScreenshake = false;
            _hasAppliedExtraVisuals = false;
            _hasAppliedTileBlend = false;
            _lastAppliedTileBlendDisabled = false;
            _lastBossState = false;
        }

        private static void OnExternalConfigSaved(ModConfig saved)
        {
            if (saved == null || _calamityConfigInstance == null || saved.GetType() != _calamityConfigInstance.GetType())
                return;

            try
            {
                if (TryGetValue(_afterimagesMember, saved, out object aiVal) && aiVal is bool aiBool) { _origAfterimages = aiBool; _hasOrigAfterimages = true; }
                if (TryGetValue(_particleLimitMember, saved, out object plVal) && plVal is int plInt) { _origParticleLimit = plInt; _hasOrigParticleLimit = true; }
                if (TryGetValue(_screenshakeMember, saved, out object ssVal) && ssVal != null) { _origScreenshake = ssVal; _hasOrigScreenshake = true; }
                if (TryGetValue(_fancyBgMember, saved, out object fbVal) && fbVal is bool fbBool) { _origFancyBg = fbBool; _hasOrigFancyBg = true; }
                if (TryGetValue(_sunkenDistortMember, saved, out object sdVal) && sdVal is bool sdBool) { _origSunkenDistort = sdBool; _hasOrigSunkenDistort = true; }
                if (TryGetValue(_textEffectsMember, saved, out object teVal) && teVal is bool teBool) { _origTextEffects = teBool; _hasOrigTextEffects = true; }
                if (TryGetValue(_tileBlendMember, saved, out object tbVal) && tbVal != null && tbVal.GetType().IsEnum) { _origTileBlend = tbVal; _hasOrigTileBlend = true; }
            }
            catch { }
        }

        private static MemberInfo FindMember(Type type, string name)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            return (MemberInfo)type.GetProperty(name, flags) ?? type.GetField(name, flags);
        }

        private static bool TryGetValue(MemberInfo m, object target, out object value)
        {
            value = null;
            if (m == null || target == null)
                return false;

            if (m is PropertyInfo p && p.CanRead)
            {
                value = p.GetValue(target);
                return true;
            }
            if (m is FieldInfo f)
            {
                value = f.GetValue(target);
                return true;
            }
            return false;
        }

        private static void SetValue(MemberInfo m, object target, object value)
        {
            if (m == null || target == null)
                return;

            if (m is PropertyInfo p && p.CanWrite)
                p.SetValue(target, value);
            else if (m is FieldInfo f && !f.IsInitOnly)
                f.SetValue(target, value);
        }
    }

    internal interface ICalamityParticleKiller
    {
        int TrimWithKill(int maxCount, bool cullOffscreen, float minX, float maxX, float minY, float maxY);
    }

    /// <summary>
    /// Calls Calamity Particle.Kill() instead of directly mutating activeParticles so Calamity's separate
    /// particlesToDraw / Pixelated / CustomShader collections stay 100% synchronized with zero ghost particles.
    /// </summary>
    internal sealed class SafeCalamityParticleKiller<TParticle> : ICalamityParticleKiller where TParticle : class
    {
        private readonly Func<object> _getList;
        private readonly Func<TParticle, Vector2> _getPos;
        private readonly Func<TParticle, int> _getTime;
        private readonly Func<TParticle, int> _getLifetime;
        private readonly Func<TParticle, bool> _getSetLifetime;
        private readonly Func<TParticle, bool> _getImportant;
        private readonly Action<TParticle> _kill;
        private readonly List<TParticle> _killCandidates = new(64);
        private bool _faulted;

        public SafeCalamityParticleKiller(Func<object> listGetter)
        {
            _getList = listGetter;
            Type pType = typeof(TParticle);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            _getPos = ParticlePoolFactory.CompileTypedPositionGetter<TParticle>();

            MethodInfo killMethod = pType.GetMethod("Kill", flags, null, Type.EmptyTypes, null);
            if (killMethod == null)
            {
                _faulted = true;
                return;
            }

            ParameterExpression p = Expression.Parameter(pType, "p");
            _kill = Expression.Lambda<Action<TParticle>>(Expression.Call(p, killMethod), p).Compile(OptimizerCache.PreferInterpretedExpressions);

            FieldInfo timeField = pType.GetField("Time", flags);
            FieldInfo lifeField = pType.GetField("Lifetime", flags);
            if (timeField != null && lifeField != null &&
                timeField.FieldType == typeof(int) && lifeField.FieldType == typeof(int))
            {
                _getTime = Expression.Lambda<Func<TParticle, int>>(Expression.Field(p, timeField), p).Compile(OptimizerCache.PreferInterpretedExpressions);
                _getLifetime = Expression.Lambda<Func<TParticle, int>>(Expression.Field(p, lifeField), p).Compile(OptimizerCache.PreferInterpretedExpressions);
            }

            PropertyInfo setLifeProp = pType.GetProperty("SetLifetime", flags);
            if (setLifeProp != null && setLifeProp.CanRead && setLifeProp.PropertyType == typeof(bool) && setLifeProp.GetIndexParameters().Length == 0)
            {
                _getSetLifetime = Expression.Lambda<Func<TParticle, bool>>(Expression.Property(p, setLifeProp), p).Compile(OptimizerCache.PreferInterpretedExpressions);
            }
            else
            {
                FieldInfo setLifeField = pType.GetField("SetLifetime", flags);
                if (setLifeField != null && setLifeField.FieldType == typeof(bool))
                    _getSetLifetime = Expression.Lambda<Func<TParticle, bool>>(Expression.Field(p, setLifeField), p).Compile(OptimizerCache.PreferInterpretedExpressions);
            }

            PropertyInfo impProp = pType.GetProperty("Important", flags);
            if (impProp != null && impProp.CanRead && impProp.PropertyType == typeof(bool) && impProp.GetIndexParameters().Length == 0)
            {
                _getImportant = Expression.Lambda<Func<TParticle, bool>>(Expression.Property(p, impProp), p).Compile(OptimizerCache.PreferInterpretedExpressions);
            }
            else
            {
                FieldInfo impField = pType.GetField("Important", flags) ?? pType.GetField("important", flags);
                if (impField != null && impField.FieldType == typeof(bool))
                    _getImportant = Expression.Lambda<Func<TParticle, bool>>(Expression.Field(p, impField), p).Compile(OptimizerCache.PreferInterpretedExpressions);
            }
        }

        public int TrimWithKill(int maxCount, bool cullOffscreen, float minX, float maxX, float minY, float maxY)
        {
            if (_faulted || Main.gamePaused)
                return 0;

            try
            {
                if (_getList() is not List<TParticle> list)
                    return 0;

                int count = list.Count;
                if (count == 0)
                    return 0;

                if (maxCount < 0)
                    maxCount = 0;

                bool mayExceedCap = count > maxCount;
                if (!cullOffscreen && !mayExceedCap)
                    return 0;

                int alive = 0;
                int killed = 0;
                bool hasLifeCheck = _getTime != null && _getLifetime != null;
                bool doCull = cullOffscreen && _getPos != null;

                _killCandidates.Clear();
                try
                {
                    // Backward pass safely handles both immediate-remove and deferred-remove Kill() implementations
                    for (int i = list.Count - 1; i >= 0; i--)
                    {
                        if (i >= list.Count)
                            continue;

                        TParticle p = list[i];
                        if (p == null)
                            continue;

                        if (hasLifeCheck)
                        {
                            int life = _getLifetime(p);
                            bool usesLifetime = _getSetLifetime != null ? _getSetLifetime(p) : (life > 0);
                            if (usesLifetime && _getTime(p) >= life)
                                continue;
                        }

                        bool isImportant = _getImportant != null && _getImportant(p);
                        if (!isImportant && doCull)
                        {
                            Vector2 pos = _getPos(p);
                            if ((pos.X != 0f || pos.Y != 0f) &&
                                (pos.X < minX || pos.X > maxX || pos.Y < minY || pos.Y > maxY))
                            {
                                _kill(p);
                                killed++;
                                continue;
                            }
                        }

                        alive++;
                        if (mayExceedCap && !isImportant)
                            _killCandidates.Add(p);
                    }

                    int excess = alive - maxCount;
                    if (excess > 0)
                    {
                        // Walk _killCandidates backward to evict the oldest surviving on-screen particles first
                        for (int k = _killCandidates.Count - 1; k >= 0 && excess > 0; k--)
                        {
                            _kill(_killCandidates[k]);
                            killed++;
                            excess--;
                        }
                    }
                }
                finally
                {
                    _killCandidates.Clear();
                }

                return killed;
            }
            catch (Exception ex)
            {
                _faulted = true;
                PatchHealthRegistry.RecordRuntimeTrip("Calamity.ParticleTrim", "CalamityMod", ex.Message,
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                return 0;
            }
        }
    }

    internal static class ScalArenaMetaballBridge<TParticle> where TParticle : class
    {
        private static Func<List<TParticle>> _getParticles;
        private static Func<TParticle, float> _getSize;
        private static TParticle _dummyParticle;
        private static uint _spawnStrideCounter;
        private static bool _faulted;

        public static bool Initialize(MemberInfo particlesMember)
        {
            try
            {
                Expression listExpr = particlesMember switch
                {
                    PropertyInfo pi => Expression.Property(null, pi),
                    FieldInfo fi => Expression.Field(null, fi),
                    _ => null
                };
                if (listExpr == null || listExpr.Type != typeof(List<TParticle>))
                    return false;

                FieldInfo sizeField = typeof(TParticle).GetField("Size", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (sizeField == null || sizeField.FieldType != typeof(float))
                    return false;

                ConstructorInfo ctor = typeof(TParticle).GetConstructor(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(Vector2), typeof(Vector2), typeof(float) },
                    null);
                if (ctor == null)
                    return false;

                TParticle dummy = (TParticle)ctor.Invoke(new object[] { Vector2.Zero, Vector2.Zero, 0f });
                if (dummy == null)
                    return false;

                _getParticles = Expression.Lambda<Func<List<TParticle>>>(listExpr)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                ParameterExpression pParam = Expression.Parameter(typeof(TParticle), "p");
                _getSize = Expression.Lambda<Func<TParticle, float>>(Expression.Field(pParam, sizeField), pParam)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                _dummyParticle = dummy;
                _spawnStrideCounter = 0u;
                _faulted = false;
                return true;
            }
            catch
            {
                Clear();
                return false;
            }
        }

        public static void Clear()
        {
            _getParticles = null;
            _getSize = null;
            _dummyParticle = null;
            _spawnStrideCounter = 0u;
            _faulted = false;
        }

        public static TParticle OnSpawnParticle(
            Func<Vector2, Vector2, float, TParticle> orig,
            Vector2 position,
            Vector2 velocity,
            float size)
        {
            // CRITICAL SAFETY: SCal's 4 solid arena border wall bars spawn with size <= 2f (SizeScaling = 0).
            // Never block arena border walls; only cull/throttle decorative flame puffs (size > 2.01f).
            if (!_faulted &&
                size > 2.01f &&
                !Main.gameMenu &&
                OptimizerCache.ConfigLoaded &&
                OptimizerCache.OptimizeCalamityMetaballs &&
                !OptimizerCache.IsMaximumParticles &&
                !OptimizerCache.ShouldBypassParticlesForCalmPC &&
                _dummyParticle != null)
            {
                try
                {
                    // 1. Zoom-aware off-screen pre-spawn culling (~75% of SCal's huge arena perimeter is off-screen)
                    if (OptimizerCache.CullOffscreenCalamityParticles &&
                        OptimizerCache.HostileProjMaxX > OptimizerCache.HostileProjMinX)
                    {
                        if (position.X < OptimizerCache.HostileProjMinX ||
                            position.X > OptimizerCache.HostileProjMaxX ||
                            position.Y < OptimizerCache.HostileProjMinY ||
                            position.Y > OptimizerCache.HostileProjMaxY)
                        {
                            return _dummyParticle;
                        }
                    }

                    // 2. Cap check
                    List<TParticle> list = _getParticles?.Invoke();
                    int cap = OptimizerCache.GetEffectiveCalamityMetaballCap();
                    if (list != null && list.Count >= cap)
                        return _dummyParticle;

                    // 3. Smooth cadence thinning under heavy stress / low-end / fill-rate-sensitive GPUs
                    if (OptimizerCache.EffectiveIsUltraLow ||
                        OptimizerCache.AdaptiveStressHeavy ||
                        (OptimizerCache.AdaptiveStressActive && OptimizerCache.IsFillRateSensitiveGpu))
                    {
                        uint c = unchecked(++_spawnStrideCounter);
                        if ((c & 1u) != 0u)
                            return _dummyParticle;
                    }
                }
                catch (Exception ex)
                {
                    _faulted = true;
                    PatchHealthRegistry.RecordRuntimeTrip("Calamity.SCalMetaball", "CalamityMod", ex.Message,
                        ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
                }
            }

            return orig(position, velocity, size);
        }

        public static void TrimSafe(int maxCount)
        {
            if (_faulted ||
                maxCount <= 0 ||
                !OptimizerCache.ConfigLoaded ||
                OptimizerCache.IsMaximumParticles ||
                OptimizerCache.ShouldBypassParticlesForCalmPC)
            {
                return;
            }

            try
            {
                List<TParticle> list = _getParticles?.Invoke();
                if (list == null || list.Count <= maxCount || _getSize == null)
                    return;

                // Remove only decorative flame puffs (size > 2.01f) from tail; NEVER touch size <= 2f border walls.
                int toRemove = list.Count - maxCount;
                for (int i = list.Count - 1; i >= 0 && toRemove > 0; i--)
                {
                    TParticle item = list[i];
                    if (item != null && _getSize(item) > 2.01f)
                    {
                        list.RemoveAt(i);
                        toRemove--;
                    }
                }
            }
            catch (Exception ex)
            {
                _faulted = true;
                PatchHealthRegistry.RecordRuntimeTrip("Calamity.SCalMetaball", "CalamityMod", ex.Message,
                    ModContent.GetInstance<global::UltraOptimizer.UltraOptimizer>());
            }
        }
    }
}
