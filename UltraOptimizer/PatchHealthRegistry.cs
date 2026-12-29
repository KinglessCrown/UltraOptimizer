using System;
using System.Collections.Generic;
using System.Text;
using Terraria.ModLoader;

namespace UltraOptimizer
{
    internal enum PatchHealthState
    {
        Active,
        Yielded,
        AutoDisabled,
        RuntimeTripped
    }

    /// <summary>
    /// Centralized fail-safe patch health registry and atomic multi-hook installer.
    /// - Tracks every registered mod patch as Active, Yielded, AutoDisabled (signature/IL changed
    ///   after a mod update), or RuntimeTripped (disabled cleanly on unexpected runtime exception).
    /// - AtomicPatchGroup ensures that if any required hook in a multi-hook patch fails to resolve
    ///   after a mod update, all partial hooks already created in that group are disposed immediately.
    /// - Zero per-frame allocations; cleared completely in UltraOptimizer.Unload().
    /// </summary>
    internal static class PatchHealthRegistry
    {
        private struct Entry
        {
            public string Id;
            public string ModName;
            public PatchHealthState State;
            public int HookCount;
            public string Detail;
        }

        private static readonly List<Entry> _entries = new(32);
        private static readonly Dictionary<string, int> _indexById = new(StringComparer.OrdinalIgnoreCase);

        internal static void RecordActive(string patchId, string modName, int hookCount, string detail = null)
        {
            Upsert(patchId, modName, PatchHealthState.Active, hookCount, detail);
        }

        internal static void RecordYielded(string patchId, string modName, string reason)
        {
            Upsert(patchId, modName, PatchHealthState.Yielded, 0, reason);
        }

        internal static void RecordAutoDisabled(string patchId, string modName, string reason, Mod loggerMod = null)
        {
            Upsert(patchId, modName, PatchHealthState.AutoDisabled, 0, reason);
            loggerMod?.Logger.Warn($"PatchHealth: auto-disabled '{patchId}' ({modName}): {reason}");
        }

        internal static void RecordRuntimeTrip(string patchId, string modName, string reason, Mod loggerMod = null)
        {
            Upsert(patchId, modName, PatchHealthState.RuntimeTripped, 0, reason);
            loggerMod?.Logger.Warn($"PatchHealth: runtime circuit-breaker tripped '{patchId}' ({modName}): {reason}");
        }

        private static void Upsert(string patchId, string modName, PatchHealthState state, int hookCount, string detail)
        {
            if (string.IsNullOrEmpty(patchId))
                return;

            Entry e = new()
            {
                Id = patchId,
                ModName = modName ?? string.Empty,
                State = state,
                HookCount = Math.Max(0, hookCount),
                Detail = detail ?? string.Empty
            };

            if (_indexById.TryGetValue(patchId, out int idx) && (uint)idx < (uint)_entries.Count)
            {
                _entries[idx] = e;
            }
            else
            {
                _indexById[patchId] = _entries.Count;
                _entries.Add(e);
            }
        }

        internal static string FormatSummary()
        {
            if (_entries.Count == 0)
                return "[UltraOptimizer Patches] No mod-specific patches registered in this session.";

            int active = 0, yielded = 0, disabled = 0, tripped = 0;
            for (int i = 0; i < _entries.Count; i++)
            {
                switch (_entries[i].State)
                {
                    case PatchHealthState.Active: active++; break;
                    case PatchHealthState.Yielded: yielded++; break;
                    case PatchHealthState.AutoDisabled: disabled++; break;
                    case PatchHealthState.RuntimeTripped: tripped++; break;
                }
            }

            var sb = new StringBuilder(320);
            sb.Append($"[UltraOptimizer Patches] Active={active} | Yielded={yielded} | AutoDisabled={disabled} | Tripped={tripped}");
            for (int i = 0; i < _entries.Count; i++)
            {
                Entry e = _entries[i];
                string tag = e.State switch
                {
                    PatchHealthState.Active => $"ON({e.HookCount}h)",
                    PatchHealthState.Yielded => "YIELD",
                    PatchHealthState.AutoDisabled => "OFF(UpdateSafe)",
                    PatchHealthState.RuntimeTripped => "TRIPPED",
                    _ => "?"
                };
                sb.Append($" | {e.Id}={tag}");
                if (!string.IsNullOrEmpty(e.Detail) && e.State != PatchHealthState.Active)
                    sb.Append($"[{e.Detail}]");
            }
            return sb.ToString();
        }

        internal static void Reset()
        {
            _entries.Clear();
            _indexById.Clear();
        }
    }

    /// <summary>
    /// Scoped atomic hook group: holds newly installed MonoMod Hook/ILHook instances until Commit().
    /// If Rollback() or Dispose() runs before Commit(), all partial hooks are disposed immediately
    /// so a half-installed patch can never linger after a target mod update.
    /// </summary>
    internal sealed class AtomicPatchGroup : IDisposable
    {
        private readonly List<IDisposable> _pending = new(4);
        private bool _committed;

        internal int Count => _pending.Count;

        internal void Add(IDisposable hook)
        {
            if (hook != null)
                _pending.Add(hook);
        }

        internal int Commit(string patchId, string modName, List<IDisposable> ownerList, string detail = null)
        {
            int count = _pending.Count;
            for (int i = 0; i < count; i++)
                ownerList.Add(_pending[i]);
            _pending.Clear();
            _committed = true;
            PatchHealthRegistry.RecordActive(patchId, modName, count, detail);
            return count;
        }

        internal void Rollback(string patchId, string modName, string reason, Mod loggerMod = null)
        {
            DisposePending();
            PatchHealthRegistry.RecordAutoDisabled(patchId, modName, reason, loggerMod);
        }

        public void Dispose()
        {
            if (!_committed)
                DisposePending();
        }

        private void DisposePending()
        {
            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                try { _pending[i]?.Dispose(); } catch { }
            }
            _pending.Clear();
        }
    }
}
