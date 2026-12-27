using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.Graphics.Effects;
using Terraria.Graphics.Light;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;
using Terraria.UI;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Client-side optimizer for The Stars Above (StarsAbove, zero hard dependency, loaded only when StarsAbove is present;
    /// deliberately does NOT touch StarsAboveDialogueSystem.WriteDialogue to keep zero overlap with tML-Pocket-Patches):
    /// 1. StarsAboveUI.ModifyInterfaceLayers batching (100% lossless): coalesces 63 separate LegacyGameInterfaceLayer
    ///    entries inserted before "Vanilla: Interface Logic 2" into 1 cached LegacyGameInterfaceLayer + 1 cached
    ///    Cutscene UI layer, eliminating 62 redundant SpriteBatch Begin/End GPU flushes and 64 per-frame layer/closure
    ///    allocations every single frame.
    /// 2. Short-circuits 5 per-tile lighting detours (10,000+ calls/frame of ModContent.ProjectileType/Math.Sin):
    ///    UnlimitedBladeWorksLighting.UBWLight, CallOfTheStarsLighting.Light, SpacePowerLighting.Light,
    ///    GoddessOfMemorySky.ApplyMinimumLight, and StarsAbove.TileLightScanner_ApplyHellLight (100% lossless).
    /// 3. Throttles GoddessOfMemoryVFXSystem.PostUpdateProjectiles 30,000-tile world-section scan when inactive.
    /// 4. Profile-gates GoddessOfMemoryVFXSystem.DrawArenaTilesAndNPCs (2 full-screen RTs + 20-tap blur),
    ///    StarsAbovePlayer.NeonVeilShaderEffect (11-tap blur), LamentCutsceneSystem.DrawCinematic (RT capture),
    ///    and GoddessOfMemoryCelestialSky.Draw (364 sprites/frame + GetData stall).
    /// 5. Save-guarded StarsAboveConfigClient sync (DisableBlur, DisableShockwaveEffect, DisableScreenShake,
    ///    StellarNovaCutsceneOption), invoking OnChanged() on sync and restore so static mirrors stay in sync.
    /// 100% iOS/Android AOT-safe (PreferInterpretedExpressions).
    /// </summary>
    public class StarsAboveOptimizerSystem : ModSystem
    {
        private static bool _active;

        // 1. StarsAboveUI 63-layer batching (diff-captured from StarsAboveUI only)
        private static Func<GameInterfaceLayer, bool> _invokeDrawSelf;
        private static GameInterfaceLayer[] _batchedUiLayers;
        private static LegacyGameInterfaceLayer _cachedBatchedUiLayer;
        private static (GameInterfaceLayer Layer, string AnchorNext)[] _cachedExtraLayers;

        // 2. 5 per-tile lighting detour caches (refreshed on main thread via EntityCensusSystem)
        private static ulong _ubwProjFlag;
        private static ulong _callOfStarsProjFlag;
        private static ulong _spacePowerProjFlag;
        private static Func<bool> _getGoddessArenaActive;
        private static Func<int> _getNeonVeilTileCount;

        private static volatile bool _hasUbwProj;
        private static volatile bool _hasCallOfStarsProj;
        private static volatile bool _hasSpacePowerProj;
        private static volatile bool _isGoddessArenaActive;
        private static volatile bool _hasNeonVeilBiome;

        // 3. GoddessOfMemoryVFXSystem section scan throttle
        private static Func<object, Projectile> _getArenaProjectile;
        private static Func<object, int> _getArenaTilesCount;
        private static int _lastScanSecX = int.MinValue;
        private static int _lastScanSecY = int.MinValue;
        private static uint _lastScanTick = uint.MaxValue;
        private static Filter _neonVeilFilter;
        private static bool _neonVeilFilterLookedUp;

        // 5. Save-guarded StarsAboveConfigClient (public fields + OnChanged())
        private static Type _cfgType;
        private static object _cfgInstance;
        private static MethodInfo _cfgOnChanged;
        private static FieldInfo _cfgDisableBlurField;
        private static FieldInfo _cfgDisableShockwaveField;
        private static FieldInfo _cfgDisableShakeField;
        private static FieldInfo _cfgCutsceneOptField;
        private static object _cutsceneNeverEnumVal;
        private static bool _origDisableBlur;
        private static bool _origDisableShockwave;
        private static bool _origDisableShake;
        private static object _origCutsceneOpt;
        private static bool _hasOrigCfg;
        private static bool _cfgApplied;
        private static uint _lastCfgRev = uint.MaxValue;
        private static int _lastCfgTier = -1;
        private static bool _lastCfgBoss;
        private static bool _lastCfgStress;

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ && ModLoader.HasMod("StarsAbove");
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            OptimizerCache.DetectLoadedMods();

            if (!ModLoader.TryGetMod("StarsAbove", out Mod saMod) || saMod.Code == null)
                return;

            Assembly saAsm = saMod.Code;
            int hooked = 0;

            hooked += SetupUiLayerBatching(saAsm);
            hooked += SetupLightingDetourCaches(saMod, saAsm);
            hooked += SetupGoddessAndVfxHooks(saAsm);
            bool cfgBound = BindClientConfig(saAsm);

            if (hooked > 0 || cfgBound)
            {
                _active = true;
                Mod.Logger.Info(
                    $"StarsAboveOpt: active ({hooked} hook(s), clientConfig={cfgBound}).");
            }
        }

        // =====================================================================
        // 1. StarsAboveUI 63-layer batching (100% visually lossless)
        // =====================================================================
        private int SetupUiLayerBatching(Assembly saAsm)
        {
            try
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type uiSysType = saAsm.GetType("StarsAbove.Systems.StarsAboveUI");
                if (uiSysType == null)
                    return 0;

                MethodInfo modifyLayers = uiSysType.GetMethod(
                    "ModifyInterfaceLayers",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(List<GameInterfaceLayer>) },
                    null);
                MethodInfo drawSelf = typeof(GameInterfaceLayer).GetMethod("DrawSelf", iFlags, null, Type.EmptyTypes, null);

                if (modifyLayers == null || drawSelf == null || drawSelf.ReturnType != typeof(bool))
                    return 0;

                ParameterExpression lParam = Expression.Parameter(typeof(GameInterfaceLayer), "layer");
                _invokeDrawSelf = Expression.Lambda<Func<GameInterfaceLayer, bool>>(
                    Expression.Call(lParam, drawSelf), lParam)
                    .Compile(OptimizerCache.PreferInterpretedExpressions);

                MonoModHooks.Add(
                    modifyLayers,
                    (Action<Action<object, List<GameInterfaceLayer>>, object, List<GameInterfaceLayer>>)OnModifyInterfaceLayers);
                return 1;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"StarsAboveOpt UI batching skipped: {ex.Message}");
                return 0;
            }
        }

        private static void OnModifyInterfaceLayers(
            Action<object, List<GameInterfaceLayer>> orig,
            object self,
            List<GameInterfaceLayer> layers)
        {
            if (!OptimizerCache.ConfigLoaded || layers == null || _invokeDrawSelf == null)
            {
                orig(self, layers);
                return;
            }

            if (_cachedBatchedUiLayer == null)
            {
                // Diff layers before vs. after orig(self, layers) so we ONLY capture layers actually added by StarsAboveUI
                var beforeSet = new HashSet<GameInterfaceLayer>(layers);
                orig(self, layers);

                int logic2Idx = FindLayerIndex(layers, "Vanilla: Interface Logic 2");
                var mainLayers = new List<GameInterfaceLayer>(64);
                var extraLayers = new List<(GameInterfaceLayer Layer, string AnchorNext)>(8);

                for (int i = 0; i < layers.Count; i++)
                {
                    GameInterfaceLayer layer = layers[i];
                    if (layer == null || beforeSet.Contains(layer))
                        continue;

                    // Find the next pre-existing anchor layer after this newly inserted layer
                    string anchorNext = null;
                    for (int j = i + 1; j < layers.Count; j++)
                    {
                        if (layers[j] != null && beforeSet.Contains(layers[j]))
                        {
                            anchorNext = layers[j].Name;
                            break;
                        }
                    }

                    if (logic2Idx >= 0 && i < logic2Idx &&
                        layer.ScaleType == InterfaceScaleType.UI &&
                        string.Equals(anchorNext, "Vanilla: Interface Logic 2", StringComparison.Ordinal))
                    {
                        mainLayers.Add(layer);
                    }
                    else
                    {
                        extraLayers.Add((layer, anchorNext));
                    }
                }

                if (mainLayers.Count >= 4)
                {
                    _batchedUiLayers = mainLayers.ToArray();
                    _cachedExtraLayers = extraLayers.Count > 0 ? extraLayers.ToArray() : Array.Empty<(GameInterfaceLayer, string)>();
                    _cachedBatchedUiLayer = new LegacyGameInterfaceLayer(
                        "StarsAbove: Batched UI",
                        DrawBatchedStarsAboveUi,
                        InterfaceScaleType.UI);
                }

                return;
            }

            int resIdx = FindLayerIndex(layers, "Vanilla: Interface Logic 2");
            if (resIdx != -1)
                layers.Insert(resIdx, _cachedBatchedUiLayer);

            var extras = _cachedExtraLayers;
            if (extras != null)
            {
                for (int i = 0; i < extras.Length; i++)
                {
                    GameInterfaceLayer extraLayer = extras[i].Layer;
                    if (extraLayer == null)
                        continue;

                    string anchor = extras[i].AnchorNext;
                    int idx = anchor != null ? FindLayerIndex(layers, anchor) : -1;
                    if (idx != -1)
                        layers.Insert(idx, extraLayer);
                    else
                        layers.Add(extraLayer);
                }
            }
        }

        private static bool DrawBatchedStarsAboveUi()
        {
            GameInterfaceLayer[] list = _batchedUiLayers;
            Func<GameInterfaceLayer, bool> drawSelf = _invokeDrawSelf;
            if (list == null || drawSelf == null)
                return true;

            for (int i = 0; i < list.Length; i++)
            {
                GameInterfaceLayer layer = list[i];
                if (layer != null && layer.Active && !drawSelf(layer))
                    return false;
            }

            return true;
        }

        private static int FindLayerIndex(List<GameInterfaceLayer> layers, string name)
        {
            int count = layers.Count;
            for (int i = 0; i < count; i++)
            {
                GameInterfaceLayer l = layers[i];
                if (l != null && string.Equals(l.Name, name, StringComparison.Ordinal))
                    return i;
            }

            return -1;
        }

        // =====================================================================
        // 2. Short-circuit 5 per-tile lighting detours (10,000+ calls/frame)
        // =====================================================================
        private delegate void OrigGetTileLightMember(
            object self,
            On_TileLightScanner.orig_GetTileLight origLight,
            TileLightScanner scanner,
            int x,
            int y,
            out Vector3 outputColor);

        private delegate void DetourGetTileLightMember(
            OrigGetTileLightMember orig,
            object self,
            On_TileLightScanner.orig_GetTileLight origLight,
            TileLightScanner scanner,
            int x,
            int y,
            out Vector3 outputColor);

        private delegate void OrigApplyHellLightMember(
            object self,
            On_TileLightScanner.orig_ApplyHellLight origLight,
            TileLightScanner scanner,
            Tile tile,
            int x,
            int y,
            ref Vector3 lightColor);

        private delegate void DetourApplyHellLightMember(
            OrigApplyHellLightMember orig,
            object self,
            On_TileLightScanner.orig_ApplyHellLight origLight,
            TileLightScanner scanner,
            Tile tile,
            int x,
            int y,
            ref Vector3 lightColor);

        private int SetupLightingDetourCaches(Mod saMod, Assembly saAsm)
        {
            int hooked = 0;
            const BindingFlags sFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            Type[] getTileLightSig =
            {
                typeof(On_TileLightScanner.orig_GetTileLight),
                typeof(TileLightScanner),
                typeof(int),
                typeof(int),
                typeof(Vector3).MakeByRefType()
            };

            Type[] applyHellLightSig =
            {
                typeof(On_TileLightScanner.orig_ApplyHellLight),
                typeof(TileLightScanner),
                typeof(Tile),
                typeof(int),
                typeof(int),
                typeof(Vector3).MakeByRefType()
            };

            // 1. UnlimitedBladeWorksLighting.UBWLight
            try
            {
                if (saMod.TryFind<ModProjectile>("UnlimitedBladeWorks", out ModProjectile ubwProj) ||
                    saMod.TryFind<ModProjectile>("UnlimitedBladeWorksProj", out ubwProj))
                {
                    Type t = saAsm.GetType("StarsAbove.Projectiles.StellarNovas.UnlimitedBladeWorksLighting");
                    MethodInfo m = t?.GetMethod("UBWLight", iFlags | BindingFlags.DeclaredOnly, null, getTileLightSig, null);
                    if (m != null)
                    {
                        ulong flag = EntityCensusSystem.RegisterProjType(ubwProj.Type);
                        if (flag != 0UL)
                        {
                            _ubwProjFlag = flag;
                            MonoModHooks.Add(m, (DetourGetTileLightMember)OnUbwLight);
                            hooked++;
                        }
                    }
                }
            }
            catch { }

            // 2. CallOfTheStarsLighting.Light
            try
            {
                if (saMod.TryFind<ModProjectile>("CallOfTheStars", out ModProjectile cosProj) ||
                    saMod.TryFind<ModProjectile>("CallOfTheStarsProj", out cosProj))
                {
                    Type t = saAsm.GetType("StarsAbove.Projectiles.Ranged.QuisUtDeus.CallOfTheStarsLighting");
                    MethodInfo m = t?.GetMethod("Light", iFlags | BindingFlags.DeclaredOnly, null, getTileLightSig, null);
                    if (m != null)
                    {
                        ulong flag = EntityCensusSystem.RegisterProjType(cosProj.Type);
                        if (flag != 0UL)
                        {
                            _callOfStarsProjFlag = flag;
                            MonoModHooks.Add(m, (DetourGetTileLightMember)OnCallOfStarsLight);
                            hooked++;
                        }
                    }
                }
            }
            catch { }

            // 3. SpacePowerLighting.Light (hostile boss projectile - tracked via EntityCensusSystem)
            try
            {
                if (saMod.TryFind<ModProjectile>("SpacePower", out ModProjectile spProj) ||
                    saMod.TryFind<ModProjectile>("SpacePowerProj", out spProj))
                {
                    Type t = saAsm.GetType("StarsAbove.Projectiles.Bosses.WarriorOfLight.SpacePowerLighting");
                    MethodInfo m = t?.GetMethod("Light", iFlags | BindingFlags.DeclaredOnly, null, getTileLightSig, null);
                    if (m != null)
                    {
                        ulong flag = EntityCensusSystem.RegisterProjType(spProj.Type);
                        if (flag != 0UL)
                        {
                            _spacePowerProjFlag = flag;
                            MonoModHooks.Add(m, (DetourGetTileLightMember)OnSpacePowerLight);
                            hooked++;
                        }
                    }
                }
            }
            catch { }

            // 4. GoddessOfMemorySky.ApplyMinimumLight
            try
            {
                Type arenaSys = saAsm.GetType("StarsAbove.Systems.GoddessOfMemoryArenaSystem");
                PropertyInfo isActiveProp = arenaSys?.GetProperty("IsActive", sFlags);
                Type skyType = saAsm.GetType("StarsAbove.Systems.GoddessOfMemorySky");
                MethodInfo m = skyType?.GetMethod("ApplyMinimumLight", iFlags | BindingFlags.DeclaredOnly, null, getTileLightSig, null);
                if (isActiveProp != null && isActiveProp.PropertyType == typeof(bool) && m != null)
                {
                    _getGoddessArenaActive = Expression.Lambda<Func<bool>>(Expression.Property(null, isActiveProp))
                        .Compile(OptimizerCache.PreferInterpretedExpressions);
                    MonoModHooks.Add(m, (DetourGetTileLightMember)OnGoddessMinLight);
                    hooked++;
                }
            }
            catch { }

            // 5. StarsAbove.TileLightScanner_ApplyHellLight
            try
            {
                Type neonCountType = saAsm.GetType("StarsAbove.Biomes.NeonVeilTileCount");
                FieldInfo countField = neonCountType?.GetField("tileCount", iFlags);
                MethodInfo getInst = typeof(ModContent).GetMethod(
                    "GetInstance", BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);
                Type modType = saAsm.GetType("StarsAbove.StarsAbove");
                MethodInfo m = modType?.GetMethod("TileLightScanner_ApplyHellLight", iFlags | BindingFlags.DeclaredOnly, null, applyHellLightSig, null);

                if (neonCountType != null && countField != null && getInst != null && m != null)
                {
                    MethodInfo closed = getInst.MakeGenericMethod(neonCountType);
                    ParameterExpression v = Expression.Variable(neonCountType, "nv");
                    _getNeonVeilTileCount = Expression.Lambda<Func<int>>(
                        Expression.Block(
                            new[] { v },
                            Expression.Assign(v, Expression.Call(closed)),
                            Expression.Condition(
                                Expression.ReferenceEqual(v, Expression.Constant(null, neonCountType)),
                                Expression.Constant(0),
                                Expression.Field(v, countField))))
                        .Compile(OptimizerCache.PreferInterpretedExpressions);

                    MonoModHooks.Add(m, (DetourApplyHellLightMember)OnApplyHellLight);
                    hooked++;
                }
            }
            catch { }

            return hooked;
        }

        private static void RefreshLightingFlagsOnMainThread()
        {
            _hasUbwProj = _ubwProjFlag != 0UL && EntityCensusSystem.HasProjFlag(_ubwProjFlag);
            _hasCallOfStarsProj = _callOfStarsProjFlag != 0UL && EntityCensusSystem.HasProjFlag(_callOfStarsProjFlag);
            _hasSpacePowerProj = _spacePowerProjFlag != 0UL && EntityCensusSystem.HasProjFlag(_spacePowerProjFlag);
            _isGoddessArenaActive = _getGoddessArenaActive != null && _getGoddessArenaActive();
            _hasNeonVeilBiome = _getNeonVeilTileCount != null && _getNeonVeilTileCount() >= 40;
        }

        private static void OnUbwLight(
            OrigGetTileLightMember orig, object self, On_TileLightScanner.orig_GetTileLight origLight,
            TileLightScanner scanner, int x, int y, out Vector3 outputColor)
        {
            if (OptimizerCache.ConfigLoaded && !_hasUbwProj)
            {
                origLight(scanner, x, y, out outputColor);
                return;
            }

            orig(self, origLight, scanner, x, y, out outputColor);
        }

        private static void OnCallOfStarsLight(
            OrigGetTileLightMember orig, object self, On_TileLightScanner.orig_GetTileLight origLight,
            TileLightScanner scanner, int x, int y, out Vector3 outputColor)
        {
            if (OptimizerCache.ConfigLoaded && !_hasCallOfStarsProj)
            {
                origLight(scanner, x, y, out outputColor);
                return;
            }

            orig(self, origLight, scanner, x, y, out outputColor);
        }

        private static void OnSpacePowerLight(
            OrigGetTileLightMember orig, object self, On_TileLightScanner.orig_GetTileLight origLight,
            TileLightScanner scanner, int x, int y, out Vector3 outputColor)
        {
            if (OptimizerCache.ConfigLoaded && !_hasSpacePowerProj)
            {
                origLight(scanner, x, y, out outputColor);
                return;
            }

            orig(self, origLight, scanner, x, y, out outputColor);
        }

        private static void OnGoddessMinLight(
            OrigGetTileLightMember orig, object self, On_TileLightScanner.orig_GetTileLight origLight,
            TileLightScanner scanner, int x, int y, out Vector3 outputColor)
        {
            if (OptimizerCache.ConfigLoaded && !_isGoddessArenaActive)
            {
                origLight(scanner, x, y, out outputColor);
                return;
            }

            orig(self, origLight, scanner, x, y, out outputColor);
        }

        private static void OnApplyHellLight(
            OrigApplyHellLightMember orig, object self, On_TileLightScanner.orig_ApplyHellLight origLight,
            TileLightScanner scanner, Tile tile, int x, int y, ref Vector3 lightColor)
        {
            if (OptimizerCache.ConfigLoaded && !_hasNeonVeilBiome)
            {
                origLight(scanner, tile, x, y, ref lightColor);
                return;
            }

            orig(self, origLight, scanner, tile, x, y, ref lightColor);
        }

        // =====================================================================
        // 3 & 4. GoddessOfMemoryVFXSystem, NeonVeilShaderEffect, LamentCutscene, CelestialSky
        // =====================================================================
        private int SetupGoddessAndVfxHooks(Assembly saAsm)
        {
            int hooked = 0;
            const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            // GoddessOfMemoryVFXSystem
            try
            {
                Type vfxType = saAsm.GetType("StarsAbove.Systems.GoddessOfMemoryVFXSystem");
                if (vfxType != null)
                {
                    MethodInfo drawArena = vfxType.GetMethod(
                        "DrawArenaTilesAndNPCs",
                        iFlags | BindingFlags.DeclaredOnly,
                        null,
                        new[] { typeof(On_Main.orig_DoDraw_WallsTilesNPCs), typeof(Main) },
                        null);
                    if (drawArena != null)
                    {
                        MonoModHooks.Add(
                            drawArena,
                            (Action<Action<object, On_Main.orig_DoDraw_WallsTilesNPCs, Main>, object, On_Main.orig_DoDraw_WallsTilesNPCs, Main>)OnDrawFinalArenaRt);
                        hooked++;
                    }

                    FieldInfo arenaProjField = vfxType.GetField("ArenaProjectile", iFlags);
                    FieldInfo arenaTilesField = vfxType.GetField("arenaTiles", iFlags);
                    MethodInfo postUpdateProjs = vfxType.GetMethod(
                        "PostUpdateProjectiles", iFlags | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);

                    if (arenaProjField != null && arenaTilesField != null && postUpdateProjs != null)
                    {
                        ParameterExpression s = Expression.Parameter(typeof(object), "s");
                        _getArenaProjectile = Expression.Lambda<Func<object, Projectile>>(
                            Expression.Field(Expression.Convert(s, vfxType), arenaProjField), s)
                            .Compile(OptimizerCache.PreferInterpretedExpressions);

                        PropertyInfo cntProp = arenaTilesField.FieldType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public);
                        if (cntProp != null)
                        {
                            ParameterExpression lVar = Expression.Variable(arenaTilesField.FieldType, "l");
                            _getArenaTilesCount = Expression.Lambda<Func<object, int>>(
                                Expression.Block(
                                    new[] { lVar },
                                    Expression.Assign(lVar, Expression.Field(Expression.Convert(s, vfxType), arenaTilesField)),
                                    Expression.Condition(
                                        Expression.ReferenceEqual(lVar, Expression.Constant(null, arenaTilesField.FieldType)),
                                        Expression.Constant(0),
                                        Expression.Property(lVar, cntProp))),
                                s).Compile(OptimizerCache.PreferInterpretedExpressions);

                            MonoModHooks.Add(postUpdateProjs, (Action<Action<object>, object>)OnGoddessPostUpdateProjs);
                            hooked++;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"StarsAboveOpt GoddessOfMemoryVFXSystem skipped: {ex.Message}");
            }

            // StarsAbovePlayer.NeonVeilShaderEffect (11-tap Gaussian reflection shader)
            try
            {
                Type playerType = saAsm.GetType("StarsAbove.StarsAbovePlayer");
                MethodInfo neonFx = playerType?.GetMethod("NeonVeilShaderEffect", iFlags | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                if (neonFx != null)
                {
                    MonoModHooks.Add(neonFx, (Action<Action<object>, object>)OnNeonVeilShaderEffect);
                    hooked++;
                }
            }
            catch { }

            // LamentCutsceneSystem.DrawCinematic
            try
            {
                Type lamentType = saAsm.GetType("StarsAbove.Systems.LamentCutsceneSystem");
                MethodInfo drawCin = lamentType?.GetMethod("DrawCinematic", iFlags | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                if (drawCin != null)
                {
                    MonoModHooks.Add(drawCin, (Action<Action<object>, object>)OnLamentDrawCinematic);
                    hooked++;
                }
            }
            catch { }

            // GoddessOfMemoryCelestialSky.Draw
            try
            {
                Type skyType = saAsm.GetType("StarsAbove.SceneEffects.CustomSkies.GoddessOfMemoryCelestialSky");
                MethodInfo drawSky = skyType?.GetMethod(
                    "Draw",
                    iFlags | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(SpriteBatch), typeof(float), typeof(float) },
                    null);
                if (drawSky != null)
                {
                    MonoModHooks.Add(
                        drawSky,
                        (Action<Action<object, SpriteBatch, float, float>, object, SpriteBatch, float, float>)OnGoddessSkyDraw);
                    hooked++;
                }
            }
            catch { }

            return hooked;
        }

        private static void OnDrawFinalArenaRt(
            Action<object, On_Main.orig_DoDraw_WallsTilesNPCs, Main> orig,
            object self,
            On_Main.orig_DoDraw_WallsTilesNPCs origDraw,
            Main main)
        {
            if (OptimizerCache.ConfigLoaded &&
                !OptimizerCache.PreserveVanillaVisuals &&
                OptimizerCache.ModBossVisualReduction &&
                (OptimizerCache.EffectiveProfileQualityTier <= 1 ||
                 OptimizerCache.IsBossStormRuntimeActive ||
                 OptimizerCache.AdaptiveStressHeavy))
            {
                origDraw(main);
                return;
            }

            orig(self, origDraw, main);
        }

        private static void OnGoddessPostUpdateProjs(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded && !Main.gameMenu && self != null &&
                _getArenaProjectile != null && _getArenaTilesCount != null)
            {
                bool activeArena = (_getGoddessArenaActive != null && _getGoddessArenaActive()) ||
                                   _getArenaProjectile(self) != null ||
                                   _getArenaTilesCount(self) > 0;

                if (!activeArena)
                {
                    Player p = Main.LocalPlayer;
                    int secX = p != null ? (int)(p.position.X / (200f * 16f)) : 0;
                    int secY = p != null ? (int)(p.position.Y / (150f * 16f)) : 0;
                    uint tick = Main.GameUpdateCount;

                    if (secX == _lastScanSecX && secY == _lastScanSecY &&
                        _lastScanTick != uint.MaxValue && (tick - _lastScanTick) < 30u)
                    {
                        return;
                    }

                    _lastScanSecX = secX;
                    _lastScanSecY = secY;
                    _lastScanTick = tick;
                }
            }

            orig(self);
        }

        private static void OnNeonVeilShaderEffect(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded &&
                !OptimizerCache.PreserveVanillaVisuals &&
                OptimizerCache.DisableCosmeticScreenFilters &&
                (OptimizerCache.EffectiveProfileQualityTier <= 1 ||
                 OptimizerCache.IsBossStormRuntimeActive ||
                 OptimizerCache.AdaptiveStressHeavy))
            {
                if (!_neonVeilFilterLookedUp)
                {
                    _neonVeilFilterLookedUp = true;
                    try { _neonVeilFilter = Filters.Scene["NeonVeilReflectionEffect"]; } catch { }
                }

                Filter filter = _neonVeilFilter;
                if (filter != null && filter.IsActive())
                    filter.Deactivate();
                return;
            }

            orig(self);
        }

        private static void OnLamentDrawCinematic(Action<object> orig, object self)
        {
            if (OptimizerCache.ConfigLoaded &&
                !OptimizerCache.PreserveVanillaVisuals &&
                OptimizerCache.ModBossVisualReduction &&
                (OptimizerCache.EffectiveProfileQualityTier == 0 || OptimizerCache.AdaptiveStressHeavy))
            {
                return;
            }

            orig(self);
        }

        private static void OnGoddessSkyDraw(
            Action<object, SpriteBatch, float, float> orig,
            object self,
            SpriteBatch sb,
            float minDepth,
            float maxDepth)
        {
            if (OptimizerCache.ConfigLoaded &&
                !OptimizerCache.PreserveVanillaVisuals &&
                OptimizerCache.EffectiveEnvironmentDetail == EnvironmentDetailMode.Minimal &&
                (OptimizerCache.EffectiveProfileQualityTier <= 1 || OptimizerCache.AdaptiveStressHeavy))
            {
                return;
            }

            orig(self, sb, minDepth, maxDepth);
        }

        // =====================================================================
        // 5. Save-guarded StarsAboveConfigClient sync (calls OnChanged()!)
        // =====================================================================
        private bool BindClientConfig(Assembly saAsm)
        {
            try
            {
                const BindingFlags iFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type cfgType = saAsm.GetType("StarsAbove.Systems.StarsAboveConfigClient");
                if (cfgType == null)
                    return false;

                _cfgType = cfgType;
                _cfgOnChanged = cfgType.GetMethod("OnChanged", iFlags, null, Type.EmptyTypes, null);
                _cfgDisableBlurField = cfgType.GetField("DisableBlur", iFlags);
                _cfgDisableShockwaveField = cfgType.GetField("DisableShockwaveEffect", iFlags);
                _cfgDisableShakeField = cfgType.GetField("DisableScreenShake", iFlags);
                _cfgCutsceneOptField = cfgType.GetField("StellarNovaCutsceneOption", iFlags);

                if (_cfgCutsceneOptField != null && _cfgCutsceneOptField.FieldType.IsEnum)
                {
                    try
                    {
                        string[] names = Enum.GetNames(_cfgCutsceneOptField.FieldType);
                        for (int i = 0; i < names.Length; i++)
                        {
                            string n = names[i];
                            if (n.IndexOf("Never", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                n.IndexOf("Disable", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                n.Equals("Off", StringComparison.OrdinalIgnoreCase))
                            {
                                _cutsceneNeverEnumVal = Enum.Parse(_cfgCutsceneOptField.FieldType, n);
                                break;
                            }
                        }
                    }
                    catch { }
                }

                if (_cfgDisableBlurField == null && _cfgDisableShockwaveField == null &&
                    _cfgDisableShakeField == null && _cfgCutsceneOptField == null)
                {
                    _cfgType = null;
                    return false;
                }

                OptimizerCache.RegisterExternalConfigGuard(RestoreClientConfig, OnExternalConfigSaved);
                return true;
            }
            catch (Exception ex)
            {
                Mod.Logger.Warn($"StarsAboveOpt StarsAboveConfigClient bind skipped: {ex.Message}");
                return false;
            }
        }

        private static bool EnsureConfigInstance()
        {
            if (_cfgInstance != null)
                return true;
            if (_cfgType == null)
                return false;

            try
            {
                MethodInfo getInst = typeof(ModContent).GetMethod(
                    "GetInstance", BindingFlags.Static | BindingFlags.Public, null, Type.EmptyTypes, null);
                object inst = getInst?.MakeGenericMethod(_cfgType).Invoke(null, null);
                if (inst == null)
                {
                    _cfgType = null;
                    return false;
                }

                if (inst is ModConfig mc && mc.Mode != ConfigScope.ClientSide)
                {
                    _cfgType = null;
                    return false;
                }

                _cfgInstance = inst;
                SnapshotOriginalsFrom(inst);
                return true;
            }
            catch
            {
                _cfgType = null;
                return false;
            }
        }

        private static void SnapshotOriginalsFrom(object source)
        {
            if (source == null || _hasOrigCfg)
                return;

            try
            {
                if (_cfgDisableBlurField != null) _origDisableBlur = (bool)_cfgDisableBlurField.GetValue(source);
                if (_cfgDisableShockwaveField != null) _origDisableShockwave = (bool)_cfgDisableShockwaveField.GetValue(source);
                if (_cfgDisableShakeField != null) _origDisableShake = (bool)_cfgDisableShakeField.GetValue(source);
                if (_cfgCutsceneOptField != null) _origCutsceneOpt = _cfgCutsceneOptField.GetValue(source);
                _hasOrigCfg = true;
            }
            catch { }
        }

        public override void PostUpdateEverything()
        {
            if (Main.dedServ || !_active || !OptimizerCache.ConfigLoaded)
                return;

            if (Main.gameMenu)
            {
                _hasUbwProj = false;
                _hasCallOfStarsProj = false;
                _hasSpacePowerProj = false;
                _isGoddessArenaActive = false;
                _hasNeonVeilBiome = false;
                return;
            }

            RefreshLightingFlagsOnMainThread();

            if (OptimizerCache.ExternalConfigUiOpen || _cfgType == null)
                return;

            uint rev = OptimizerCache.ConfigRevision;
            int tier = OptimizerCache.EffectiveProfileQualityTier;
            bool boss = OptimizerCache.IsBossStormRuntimeActive;
            bool stress = OptimizerCache.AdaptiveStressHeavy;

            if (rev == _lastCfgRev && tier == _lastCfgTier && boss == _lastCfgBoss && stress == _lastCfgStress && _cfgInstance != null)
                return;

            if (!EnsureConfigInstance())
                return;

            _lastCfgRev = rev;
            _lastCfgTier = tier;
            _lastCfgBoss = boss;
            _lastCfgStress = stress;

            SyncClientConfig(tier, boss, stress);
        }

        private static void SyncClientConfig(int tier, bool boss, bool stress)
        {
            if (_cfgInstance == null || !_hasOrigCfg)
                return;

            try
            {
                bool preserveVanilla = OptimizerCache.PreserveVanillaVisuals;
                bool changed = false;

                if (_cfgDisableBlurField != null)
                {
                    bool wantBlurOff = (!preserveVanilla && OptimizerCache.DisableCosmeticScreenFilters && (tier <= 2 || boss || stress))
                        || _origDisableBlur;
                    if ((bool)_cfgDisableBlurField.GetValue(_cfgInstance) != wantBlurOff)
                    {
                        _cfgDisableBlurField.SetValue(_cfgInstance, wantBlurOff);
                        changed = true;
                        if (wantBlurOff != _origDisableBlur) _cfgApplied = true;
                    }
                }

                if (_cfgDisableShockwaveField != null)
                {
                    bool wantShockOff = (!preserveVanilla && OptimizerCache.DisableCosmeticScreenFilters && (tier <= 1 || boss || stress))
                        || _origDisableShockwave;
                    if ((bool)_cfgDisableShockwaveField.GetValue(_cfgInstance) != wantShockOff)
                    {
                        _cfgDisableShockwaveField.SetValue(_cfgInstance, wantShockOff);
                        changed = true;
                        if (wantShockOff != _origDisableShockwave) _cfgApplied = true;
                    }
                }

                if (_cfgDisableShakeField != null)
                {
                    bool wantShakeOff = (!preserveVanilla && OptimizerCache.DisableCalamityScreenshake) || _origDisableShake;
                    if ((bool)_cfgDisableShakeField.GetValue(_cfgInstance) != wantShakeOff)
                    {
                        _cfgDisableShakeField.SetValue(_cfgInstance, wantShakeOff);
                        changed = true;
                        if (wantShakeOff != _origDisableShake) _cfgApplied = true;
                    }
                }

                if (_cfgCutsceneOptField != null && _cutsceneNeverEnumVal != null && _origCutsceneOpt != null)
                {
                    bool disableOgv = !preserveVanilla && OptimizerCache.ModBossVisualReduction && (tier <= 1 || stress);
                    object wantOpt = disableOgv ? _cutsceneNeverEnumVal : _origCutsceneOpt;
                    object curOpt = _cfgCutsceneOptField.GetValue(_cfgInstance);
                    if (!Equals(curOpt, wantOpt))
                    {
                        _cfgCutsceneOptField.SetValue(_cfgInstance, wantOpt);
                        changed = true;
                        if (disableOgv) _cfgApplied = true;
                    }
                }

                if (changed)
                    _cfgOnChanged?.Invoke(_cfgInstance, null);
            }
            catch { }
        }

        private static void RestoreClientConfig()
        {
            if (!_cfgApplied || _cfgInstance == null || !_hasOrigCfg)
                return;

            try
            {
                _cfgDisableBlurField?.SetValue(_cfgInstance, _origDisableBlur);
                _cfgDisableShockwaveField?.SetValue(_cfgInstance, _origDisableShockwave);
                _cfgDisableShakeField?.SetValue(_cfgInstance, _origDisableShake);
                if (_cfgCutsceneOptField != null && _origCutsceneOpt != null)
                    _cfgCutsceneOptField.SetValue(_cfgInstance, _origCutsceneOpt);
                _cfgOnChanged?.Invoke(_cfgInstance, null);
            }
            catch { }

            _cfgApplied = false;
            _lastCfgRev = uint.MaxValue;
        }

        private static void OnExternalConfigSaved(ModConfig saved)
        {
            if (saved == null || _cfgType == null || saved.GetType() != _cfgType)
                return;

            // Keep _cfgInstance bound to the live ModContent.GetInstance<T>() singleton;
            // only snapshot the user's new saved values from the UI pendingConfig copy.
            _hasOrigCfg = false;
            _cfgApplied = false;
            _lastCfgRev = uint.MaxValue;
            SnapshotOriginalsFrom(saved);
        }

        public override void OnWorldUnload()
        {
            if (Main.dedServ)
                return;

            RestoreClientConfig();
            _hasUbwProj = false;
            _hasCallOfStarsProj = false;
            _hasSpacePowerProj = false;
            _isGoddessArenaActive = false;
            _hasNeonVeilBiome = false;
            _lastScanSecX = int.MinValue;
            _lastScanSecY = int.MinValue;
            _lastScanTick = uint.MaxValue;
        }

        public override void Unload()
        {
            RestoreClientConfig();

            _active = false;
            _invokeDrawSelf = null;
            _batchedUiLayers = null;
            _cachedBatchedUiLayer = null;
            _cachedExtraLayers = null;

            _ubwProjFlag = 0UL;
            _callOfStarsProjFlag = 0UL;
            _spacePowerProjFlag = 0UL;
            _getGoddessArenaActive = null;
            _getNeonVeilTileCount = null;
            _hasUbwProj = false;
            _hasCallOfStarsProj = false;
            _hasSpacePowerProj = false;
            _isGoddessArenaActive = false;
            _hasNeonVeilBiome = false;

            _getArenaProjectile = null;
            _getArenaTilesCount = null;
            _lastScanSecX = int.MinValue;
            _lastScanSecY = int.MinValue;
            _lastScanTick = uint.MaxValue;
            _neonVeilFilter = null;
            _neonVeilFilterLookedUp = false;

            _cfgType = null;
            _cfgInstance = null;
            _cfgOnChanged = null;
            _cfgDisableBlurField = null;
            _cfgDisableShockwaveField = null;
            _cfgDisableShakeField = null;
            _cfgCutsceneOptField = null;
            _cutsceneNeverEnumVal = null;
            _origCutsceneOpt = null;
            _hasOrigCfg = false;
            _cfgApplied = false;
            _lastCfgRev = uint.MaxValue;
            _lastCfgTier = -1;
            _lastCfgBoss = false;
            _lastCfgStress = false;
        }
    }
}
