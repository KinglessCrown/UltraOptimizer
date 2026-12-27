using System;
using Terraria;
using Terraria.ModLoader;

namespace UltraOptimizer.Systems
{
    /// <summary>
    /// Unified single-pass, L1-cache-resident per-tick entity census using precomputed 64-bit feature bitmasks.
    /// Replaces redundant per-mod 1,000-slot projectile / 200-slot NPC scans and runtime Type.IsInstanceOfType()
    /// walks with a single tight integer-indexed bitmask pass per tick (O(1) single-cycle queries for every consumer).
    /// Zero allocations, zero virtual calls, zero reflection in the per-tick hot path.
    /// </summary>
    public class EntityCensusSystem : ModSystem
    {
        private static ulong[] _projFlagsByType = Array.Empty<ulong>();
        private static ulong[] _npcFlagsByType = Array.Empty<ulong>();
        private static int _nextProjBit;
        private static int _nextNpcBit;

        private static uint _censusPhase;
        private static ulong _projScanStamp = ulong.MaxValue;
        private static ulong _activeProjMask;
        private static int[] _activeProjSlots = new int[1024];
        private static int _activeProjCount;

        private static ulong _npcScanStamp = ulong.MaxValue;
        private static ulong _activeNpcMask;
        private static int[] _activeNpcSlots = new int[256];
        private static int _activeNpcCount;

        public override bool IsLoadingEnabled(Mod mod)
        {
            return !Main.dedServ;
        }

        public override void PreUpdateEntities()
        {
            if (Main.dedServ)
                return;

            _censusPhase = 0u;
            _projScanStamp = ulong.MaxValue;
            _npcScanStamp = ulong.MaxValue;
        }

        public override void PostUpdateEverything()
        {
            if (Main.dedServ)
                return;

            _censusPhase = 1u;
            _projScanStamp = ulong.MaxValue;
            _npcScanStamp = ulong.MaxValue;
        }

        private static void EnsureProjTable()
        {
            int count = ProjectileLoader.ProjectileCount;
            if (count > _projFlagsByType.Length)
                Array.Resize(ref _projFlagsByType, count);
        }

        private static void EnsureNpcTable()
        {
            int count = NPCLoader.NPCCount;
            if (count > _npcFlagsByType.Length)
                Array.Resize(ref _npcFlagsByType, count);
        }

        internal static ulong AllocateProjBit()
        {
            if (_nextProjBit >= 64)
                return 0UL;
            return 1UL << (_nextProjBit++);
        }

        internal static ulong AllocateNpcBit()
        {
            if (_nextNpcBit >= 64)
                return 0UL;
            return 1UL << (_nextNpcBit++);
        }

        internal static ulong RegisterProjType(int projType)
        {
            if (projType < 0)
                return 0UL;

            EnsureProjTable();
            if ((uint)projType >= (uint)_projFlagsByType.Length)
                return 0UL;

            ulong bit = AllocateProjBit();
            if (bit == 0UL)
                return 0UL;

            _projFlagsByType[projType] |= bit;
            return bit;
        }

        internal static ulong RegisterProjTypes(params int[] projTypes)
        {
            if (projTypes == null || projTypes.Length == 0)
                return 0UL;

            EnsureProjTable();
            ulong bit = 0UL;
            for (int i = 0; i < projTypes.Length; i++)
            {
                int t = projTypes[i];
                if ((uint)t < (uint)_projFlagsByType.Length)
                {
                    if (bit == 0UL)
                    {
                        bit = AllocateProjBit();
                        if (bit == 0UL)
                            return 0UL;
                    }
                    _projFlagsByType[t] |= bit;
                }
            }

            return bit;
        }

        internal static ulong RegisterProjAssignableTo(params Type[] baseOrInterfaceTypes)
        {
            if (baseOrInterfaceTypes == null || baseOrInterfaceTypes.Length == 0)
                return 0UL;

            EnsureProjTable();
            int count = _projFlagsByType.Length;
            ulong bit = 0UL;

            for (int t = 0; t < count; t++)
            {
                ModProjectile mp = ProjectileLoader.GetProjectile(t);
                if (mp == null)
                    continue;

                Type mpType = mp.GetType();
                bool match = false;
                for (int k = 0; k < baseOrInterfaceTypes.Length; k++)
                {
                    Type target = baseOrInterfaceTypes[k];
                    if (target != null && target.IsAssignableFrom(mpType))
                    {
                        match = true;
                        break;
                    }
                }

                if (match)
                {
                    if (bit == 0UL)
                    {
                        bit = AllocateProjBit();
                        if (bit == 0UL)
                            return 0UL;
                    }
                    _projFlagsByType[t] |= bit;
                }
            }

            return bit;
        }

        internal static ulong RegisterNpcType(int npcType)
        {
            if (npcType < 0)
                return 0UL;

            EnsureNpcTable();
            if ((uint)npcType >= (uint)_npcFlagsByType.Length)
                return 0UL;

            ulong bit = AllocateNpcBit();
            if (bit == 0UL)
                return 0UL;

            _npcFlagsByType[npcType] |= bit;
            return bit;
        }

        internal static ulong RegisterNpcAssignableTo(params Type[] baseOrInterfaceTypes)
        {
            if (baseOrInterfaceTypes == null || baseOrInterfaceTypes.Length == 0)
                return 0UL;

            EnsureNpcTable();
            int count = _npcFlagsByType.Length;
            ulong bit = 0UL;

            for (int t = 0; t < count; t++)
            {
                ModNPC mn = NPCLoader.GetNPC(t);
                if (mn == null)
                    continue;

                Type mnType = mn.GetType();
                bool match = false;
                for (int k = 0; k < baseOrInterfaceTypes.Length; k++)
                {
                    Type target = baseOrInterfaceTypes[k];
                    if (target != null && target.IsAssignableFrom(mnType))
                    {
                        match = true;
                        break;
                    }
                }

                if (match)
                {
                    if (bit == 0UL)
                    {
                        bit = AllocateNpcBit();
                        if (bit == 0UL)
                            return 0UL;
                    }
                    _npcFlagsByType[t] |= bit;
                }
            }

            return bit;
        }

        private static ulong GetCurrentStamp()
        {
            return ((ulong)Main.GameUpdateCount << 1) | _censusPhase;
        }

        internal static bool HasProjFlag(ulong bit)
        {
            if (bit == 0UL)
                return false;

            ulong stamp = GetCurrentStamp();
            if (stamp != _projScanStamp)
                RefreshProjectiles(stamp);

            return (_activeProjMask & bit) != 0UL;
        }

        internal static bool HasNpcFlag(ulong bit)
        {
            if (bit == 0UL)
                return false;

            ulong stamp = GetCurrentStamp();
            if (stamp != _npcScanStamp)
                RefreshNpcs(stamp);

            return (_activeNpcMask & bit) != 0UL;
        }

        internal static int GetActiveProjectileSlots(out int[] slots)
        {
            ulong stamp = GetCurrentStamp();
            if (stamp != _projScanStamp)
                RefreshProjectiles(stamp);

            slots = _activeProjSlots;
            return _activeProjCount;
        }

        internal static int GetActiveNpcSlots(out int[] slots)
        {
            ulong stamp = GetCurrentStamp();
            if (stamp != _npcScanStamp)
                RefreshNpcs(stamp);

            slots = _activeNpcSlots;
            return _activeNpcCount;
        }

        private static void RefreshProjectiles(ulong stamp)
        {
            _projScanStamp = stamp;
            ulong mask = 0UL;
            int activeCount = 0;
            Projectile[] projs = Main.projectile;

            if (projs != null)
            {
                int lim = Math.Min(Main.maxProjectiles, projs.Length);
                if (_activeProjSlots.Length < lim)
                    _activeProjSlots = new int[lim];

                int[] activeSlots = _activeProjSlots;
                ulong[] table = _projFlagsByType;
                int tableLen = table.Length;

                for (int i = 0; i < lim; i++)
                {
                    Projectile p = projs[i];
                    if (p != null && p.active)
                    {
                        activeSlots[activeCount++] = i;
                        int t = p.type;
                        if ((uint)t < (uint)tableLen)
                            mask |= table[t];
                    }
                }
            }

            _activeProjCount = activeCount;
            _activeProjMask = mask;
        }

        private static void RefreshNpcs(ulong stamp)
        {
            _npcScanStamp = stamp;
            ulong mask = 0UL;
            int activeCount = 0;
            NPC[] npcs = Main.npc;

            if (npcs != null)
            {
                int lim = Math.Min(Main.maxNPCs, npcs.Length);
                if (_activeNpcSlots.Length < lim)
                    _activeNpcSlots = new int[lim];

                int[] activeSlots = _activeNpcSlots;
                ulong[] table = _npcFlagsByType;
                int tableLen = table.Length;

                for (int i = 0; i < lim; i++)
                {
                    NPC n = npcs[i];
                    if (n != null && n.active)
                    {
                        activeSlots[activeCount++] = i;
                        int t = n.type;
                        if ((uint)t < (uint)tableLen)
                            mask |= table[t];
                    }
                }
            }

            _activeNpcCount = activeCount;
            _activeNpcMask = mask;
        }

        public override void OnWorldUnload()
        {
            if (Main.dedServ)
                return;

            _censusPhase = 0u;
            _projScanStamp = ulong.MaxValue;
            _activeProjMask = 0UL;
            _activeProjCount = 0;
            _npcScanStamp = ulong.MaxValue;
            _activeNpcMask = 0UL;
            _activeNpcCount = 0;
        }

        public override void Unload()
        {
            _projFlagsByType = Array.Empty<ulong>();
            _npcFlagsByType = Array.Empty<ulong>();
            _nextProjBit = 0;
            _nextNpcBit = 0;
            _censusPhase = 0u;
            _projScanStamp = ulong.MaxValue;
            _activeProjMask = 0UL;
            _activeProjSlots = new int[1024];
            _activeProjCount = 0;
            _npcScanStamp = ulong.MaxValue;
            _activeNpcMask = 0UL;
            _activeNpcSlots = new int[256];
            _activeNpcCount = 0;
        }
    }
}
