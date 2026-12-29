using Terraria.ModLoader;

namespace UltraOptimizer
{
    public class UltraOptimizer : Mod
    {
        public override void Unload()
        {
            UltraOptimizerConfig.ClearInstance();
            OptimizerCache.Reset();
            PatchHealthRegistry.Reset();
        }
    }
}
