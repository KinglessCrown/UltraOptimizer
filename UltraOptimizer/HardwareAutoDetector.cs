using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.ModLoader;

namespace UltraOptimizer
{
    /// <summary>
    /// Platform-agnostic hardware, GPU, CPU topology, renderer backend, and modpack-weight auto-detector
    /// for Android, iOS, and Desktop/Laptop/Handheld PC (Windows / Linux / macOS).
    /// Uses digit-boundary-safe token matching so shorter model numbers (e.g. Mali-G71, Mali-G51, RX 550)
    /// can never misclassify newer models (Mali-G710/G715, Mali-G510, RX 5500).
    /// Runs only once at load (with a single safe post-GraphicsDevice refresh before PostSetupContent hooks) --
    /// zero per-frame work and zero allocations in hot paths.
    /// </summary>
    internal static class HardwareAutoDetector
    {
        internal struct DetectionResult
        {
            public DeviceProfileMode Tier;
            public string Summary;
            public GpuFamilyKind GpuFamily;
            public CpuTierKind CpuTier;
            public RendererBackendKind Renderer;
            public bool IsFillRateSensitiveGpu;
            public bool IsHighDrawCallOverheadRenderer;
            public bool IsWeakCpu;
            public int CpuMaxMhz;
            public bool HasBigCores;
            public float PhysicalRamGiB;
        }

        internal struct ArmCpuTopology
        {
            public bool HasPrimeCores;
            public bool HasBigCores;
            public bool HasLittleCores;
            public int MaxMhz;
            public int BigClusterCount;
        }

        internal struct FnaLogClues
        {
            public string Driver;
            public string Renderer;
            public string Backend;
            public string GpuProfileLine;
        }

        private static readonly string[] HeavyModNames =
        {
            "CalamityMod",
            "InfernumMode",
            "NoxusBoss",
            "FargowiltasSouls",
            "CalamityOverhaul",
            "WoTM",
            "CatalystMod",
            "CalamityHunt",
            "CalamityEntropy",
            "CalamityFables",
            "StarlightRiver",
            "TerrariaOverhaul",
            "Stellamod",
            "StarsAbove",
            "SpiritReforged",
            "Redemption",
            "VFXPlus",
            "ThoriumMod"
        };

        // =====================================================================
        // Software / virtualized renderers (always UltraLow on every platform)
        // =====================================================================
        private static readonly string[] SoftwareRendererTokens =
        {
            "SwiftShader",
            "llvmpipe",
            "lavapipe",
            "softpipe",
            "Microsoft Basic Render Driver",
            "GDI Generic",
            "VMware SVGA",
            "VirtualBox",
            "Parallels Display",
            "QXL"
        };

        // =====================================================================
        // ANDROID / MOBILE GPU & SoC CATALOG (ordered: Flagship -> Mid -> Entry)
        // Digit-boundary matching guarantees Mali-G71 != Mali-G710, Mali-G51 != Mali-G510, etc.
        // =====================================================================
        private static readonly (string Token, string Label)[] AndroidFlagshipTokens =
        {
            // Qualcomm Snapdragon 8-series & 7+ Gen 3 / X-series Flagship GPUs
            ("Adreno 850", "Adreno 850"), ("Adreno (TM) 850", "Adreno 850"), ("Adreno850", "Adreno 850"),
            ("Adreno 840", "Adreno 840"), ("Adreno (TM) 840", "Adreno 840"), ("Adreno840", "Adreno 840"),
            ("Adreno 830", "Adreno 830"), ("Adreno (TM) 830", "Adreno 830"), ("Adreno830", "Adreno 830"),
            ("Adreno 829", "Adreno 829"), ("Adreno (TM) 829", "Adreno 829"), ("Adreno829", "Adreno 829"),
            ("Adreno 825", "Adreno 825"), ("Adreno (TM) 825", "Adreno 825"), ("Adreno825", "Adreno 825"),
            ("Adreno 750", "Adreno 750"), ("Adreno (TM) 750", "Adreno 750"), ("Adreno750", "Adreno 750"),
            ("Adreno 740", "Adreno 740"), ("Adreno (TM) 740", "Adreno 740"), ("Adreno740", "Adreno 740"),
            ("Adreno 735", "Adreno 735"), ("Adreno (TM) 735", "Adreno 735"), ("Adreno735", "Adreno 735"),
            ("Adreno 732", "Adreno 732"), ("Adreno (TM) 732", "Adreno 732"), ("Adreno732", "Adreno 732"),
            ("Adreno 730", "Adreno 730"), ("Adreno (TM) 730", "Adreno 730"), ("Adreno730", "Adreno 730"),
            // ARM Immortalis & Flagship Mali
            ("Immortalis-G925", "Immortalis-G925"),
            ("Immortalis-G720", "Immortalis-G720"),
            ("Immortalis-G715", "Immortalis-G715"),
            ("Immortalis", "Immortalis"),
            ("Mali-G925", "Mali-G925"),
            ("Mali-G720", "Mali-G720"),
            ("Mali-G715", "Mali-G715"),
            // Samsung Xclipse 9xx (AMD RDNA Flagship)
            ("Xclipse 960", "Xclipse 960"),
            ("Xclipse 950", "Xclipse 950"),
            ("Xclipse 940", "Xclipse 940"),
            ("Xclipse 920", "Xclipse 920"),
            // Huawei Maleoon 920 & Imagination Flagship DXT/CXT (Tensor G5+)
            ("Maleoon 920", "Maleoon 920"),
            ("PowerVR DXT", "PowerVR DXT"),
            ("IMG DXT", "IMG DXT"),
            ("PowerVR CXT", "PowerVR CXT"),
            ("IMG CXT", "IMG CXT"),
            // Renderer-independent Flagship SoC codes
            ("SM8850", "SM8850 / SD 8 Elite 2"),
            ("SM8845", "SM8845 / SD 8 Gen 5"),
            ("SM8750", "SM8750 / SD 8 Elite"),
            ("SM8735", "SM8735 / SD 8s Gen 4"),
            ("SM8650", "SM8650 / SD 8 Gen 3"),
            ("SM8635", "SM8635 / SD 8s Gen 3"),
            ("SM8550", "SM8550 / SD 8 Gen 2"),
            ("SM8475", "SM8475 / SD 8+ Gen 1"),
            ("SM8450", "SM8450 / SD 8 Gen 1"),
            ("SM7675", "SM7675 / SD 7+ Gen 3"),
            ("MT6993", "Dimensity 9500"),
            ("MT6991", "Dimensity 9400"),
            ("MT6989", "Dimensity 9300"),
            ("MT6985", "Dimensity 9200"),
            ("MT6983", "Dimensity 9000"),
            ("MT6899", "Dimensity 8400"),
            ("MT6897", "Dimensity 8300/8350"),
            ("Exynos 2600", "Exynos 2600"),
            ("Exynos 2500", "Exynos 2500"),
            ("Exynos 2400", "Exynos 2400"),
            ("Exynos 2200", "Exynos 2200"),
            ("s5e9955", "Exynos 2500"),
            ("s5e9945", "Exynos 2400"),
            ("s5e9925", "Exynos 2200"),
            ("Kirin 9020", "Kirin 9020")
        };

        private static readonly (string Token, string Label)[] AndroidMidMobileTokens =
        {
            // Qualcomm Mid-Range & Former Flagship GPUs (SD 845-888, 7xx, 6 Gen 1/3/4)
            ("Adreno 810", "Adreno 810"), ("Adreno (TM) 810", "Adreno 810"), ("Adreno810", "Adreno 810"),
            ("Adreno 725", "Adreno 725"), ("Adreno (TM) 725", "Adreno 725"), ("Adreno725", "Adreno 725"),
            ("Adreno 720", "Adreno 720"), ("Adreno (TM) 720", "Adreno 720"), ("Adreno720", "Adreno 720"),
            ("Adreno 710", "Adreno 710"), ("Adreno (TM) 710", "Adreno 710"), ("Adreno710", "Adreno 710"),
            ("Adreno 660", "Adreno 660"), ("Adreno (TM) 660", "Adreno 660"), ("Adreno660", "Adreno 660"),
            ("Adreno 650", "Adreno 650"), ("Adreno (TM) 650", "Adreno 650"), ("Adreno650", "Adreno 650"),
            ("Adreno 644", "Adreno 644"), ("Adreno (TM) 644", "Adreno 644"), ("Adreno644", "Adreno 644"),
            ("Adreno 642L", "Adreno 642L"), ("Adreno (TM) 642L", "Adreno 642L"), ("Adreno642L", "Adreno 642L"),
            ("Adreno 642", "Adreno 642"), ("Adreno (TM) 642", "Adreno 642"), ("Adreno642", "Adreno 642"),
            ("Adreno 640", "Adreno 640"), ("Adreno (TM) 640", "Adreno 640"), ("Adreno640", "Adreno 640"),
            ("Adreno 630", "Adreno 630"), ("Adreno (TM) 630", "Adreno 630"), ("Adreno630", "Adreno 630"),
            // ARM Mid-Range & Former Flagship Mali
            ("Mali-G710", "Mali-G710"),
            ("Mali-G615", "Mali-G615"),
            ("Mali-G610", "Mali-G610"),
            ("Mali-G510", "Mali-G510"),
            ("Mali-G78", "Mali-G78"),
            ("Mali-G77", "Mali-G77"),
            ("Mali-G76", "Mali-G76"),
            ("Mali-G68", "Mali-G68"),
            // Samsung Xclipse 5xx, Huawei Maleoon 910, Imagination BXS, NVIDIA Tegra
            ("Xclipse 550", "Xclipse 550"),
            ("Xclipse 540", "Xclipse 540"),
            ("Xclipse 530", "Xclipse 530"),
            ("Maleoon 910", "Maleoon 910"),
            ("PowerVR BXS", "PowerVR BXS"),
            ("IMG BXS", "IMG BXS"),
            ("Tegra X1", "Tegra X1"),
            ("NVIDIA Tegra", "NVIDIA Tegra"),
            // Qualcomm Mid SoCs
            ("SM8350", "SM8350 / SD 888"),
            ("SM8250", "SM8250 / SD 865/870"),
            ("SM8150", "SM8150 / SD 855/860"),
            ("SDM845", "SDM845 / SD 845"),
            ("SM7635", "SM7635 / SD 7s Gen 3"),
            ("SM7550", "SM7550 / SD 7 Gen 3"),
            ("SM7475", "SM7475 / SD 7+ Gen 2"),
            ("SM7450", "SM7450 / SD 7 Gen 1"),
            ("SM7435", "SM7435 / SD 7s Gen 2"),
            ("SM7325", "SM7325 / SD 778G"),
            ("SM7315", "SM7315 / SD 778G"),
            ("SM6650", "SM6650 / SD 6 Gen 4"),
            ("SM6475", "SM6475 / SD 6 Gen 3"),
            ("SM6450", "SM6450 / SD 6 Gen 1"),
            // MediaTek Dimensity Mid SoCs
            ("MT6896", "Dimensity 8200"),
            ("MT6895", "Dimensity 8100"),
            ("MT6893", "Dimensity 1200/1300"),
            ("MT6891", "Dimensity 1100"),
            ("MT6889", "Dimensity 1000"),
            ("MT6886", "Dimensity 7200"),
            ("MT6885", "Dimensity 1000"),
            ("MT6878", "Dimensity 7300"),
            ("MT6877", "Dimensity 7050/1080"),
            ("MT6875", "Dimensity 820"),
            ("MT6873", "Dimensity 800"),
            // Samsung Exynos Mid & Google Tensor & Kirin Mid/Former Flagship
            ("Exynos 2100", "Exynos 2100"),
            ("Exynos 1580", "Exynos 1580"),
            ("Exynos 1480", "Exynos 1480"),
            ("Exynos 1380", "Exynos 1380"),
            ("s5e9840", "Exynos 2100"),
            ("s5e8855", "Exynos 1580"),
            ("s5e8845", "Exynos 1480"),
            ("s5e8835", "Exynos 1380"),
            ("ZumaPro", "Tensor G4"),
            ("Zuma", "Tensor G3"),
            ("GS201", "Tensor G2"),
            ("GS101", "Tensor G1"),
            ("Kirin 9010", "Kirin 9010"),
            ("Kirin 9000", "Kirin 9000"),
            ("Kirin 990", "Kirin 990"),
            ("Kirin 985", "Kirin 985"),
            ("Kirin 980", "Kirin 980"),
            ("Kirin 820", "Kirin 820")
        };

        private static readonly (string Token, string Label)[] AndroidUltraLowTokens =
        {
            // Qualcomm Entry / Budget / Legacy Adreno (620 down to 200)
            ("Adreno 620", "Adreno 620"), ("Adreno (TM) 620", "Adreno 620"), ("Adreno620", "Adreno 620"),
            ("Adreno 619L", "Adreno 619L"), ("Adreno (TM) 619L", "Adreno 619L"), ("Adreno619L", "Adreno 619L"),
            ("Adreno 619", "Adreno 619"), ("Adreno (TM) 619", "Adreno 619"), ("Adreno619", "Adreno 619"),
            ("Adreno 618", "Adreno 618"), ("Adreno (TM) 618", "Adreno 618"), ("Adreno618", "Adreno 618"),
            ("Adreno 616", "Adreno 616"), ("Adreno (TM) 616", "Adreno 616"), ("Adreno616", "Adreno 616"),
            ("Adreno 615", "Adreno 615"), ("Adreno (TM) 615", "Adreno 615"), ("Adreno615", "Adreno 615"),
            ("Adreno 613", "Adreno 613"), ("Adreno (TM) 613", "Adreno 613"), ("Adreno613", "Adreno 613"),
            ("Adreno 612", "Adreno 612"), ("Adreno (TM) 612", "Adreno 612"), ("Adreno612", "Adreno 612"),
            ("Adreno 610", "Adreno 610"), ("Adreno (TM) 610", "Adreno 610"), ("Adreno610", "Adreno 610"),
            ("Adreno 540", "Adreno 540"), ("Adreno (TM) 540", "Adreno 540"), ("Adreno540", "Adreno 540"),
            ("Adreno 530", "Adreno 530"), ("Adreno (TM) 530", "Adreno 530"), ("Adreno530", "Adreno 530"),
            ("Adreno 512", "Adreno 512"), ("Adreno (TM) 512", "Adreno 512"), ("Adreno512", "Adreno 512"),
            ("Adreno 510", "Adreno 510"), ("Adreno (TM) 510", "Adreno 510"), ("Adreno510", "Adreno 510"),
            ("Adreno 509", "Adreno 509"), ("Adreno (TM) 509", "Adreno 509"), ("Adreno509", "Adreno 509"),
            ("Adreno 508", "Adreno 508"), ("Adreno (TM) 508", "Adreno 508"), ("Adreno508", "Adreno 508"),
            ("Adreno 506", "Adreno 506"), ("Adreno (TM) 506", "Adreno 506"), ("Adreno506", "Adreno 506"),
            ("Adreno 505", "Adreno 505"), ("Adreno (TM) 505", "Adreno 505"), ("Adreno505", "Adreno 505"),
            ("Adreno 504", "Adreno 504"), ("Adreno (TM) 504", "Adreno 504"), ("Adreno504", "Adreno 504"),
            ("Adreno 430", "Adreno 430"), ("Adreno (TM) 430", "Adreno 430"),
            ("Adreno 420", "Adreno 420"), ("Adreno (TM) 420", "Adreno 420"),
            ("Adreno 418", "Adreno 418"), ("Adreno (TM) 418", "Adreno 418"),
            ("Adreno 405", "Adreno 405"), ("Adreno (TM) 405", "Adreno 405"),
            ("Adreno 330", "Adreno 330"), ("Adreno (TM) 330", "Adreno 330"),
            ("Adreno 320", "Adreno 320"), ("Adreno (TM) 320", "Adreno 320"),
            ("Adreno 308", "Adreno 308"), ("Adreno (TM) 308", "Adreno 308"),
            ("Adreno 306", "Adreno 306"), ("Adreno (TM) 306", "Adreno 306"),
            ("Adreno 305", "Adreno 305"), ("Adreno (TM) 305", "Adreno 305"),
            ("Adreno 304", "Adreno 304"), ("Adreno (TM) 304", "Adreno 304"),
            // ARM Entry / Legacy Mali (bounded: Mali-G71 != Mali-G710, Mali-G72 != Mali-G720, Mali-G51 != Mali-G510)
            ("Mali-G57", "Mali-G57"),
            ("Mali-G52", "Mali-G52"),
            ("Mali-G51", "Mali-G51"),
            ("Mali-G310", "Mali-G310"),
            ("Mali-G31", "Mali-G31"),
            ("Mali-G72", "Mali-G72"),
            ("Mali-G71", "Mali-G71"),
            ("Mali-T880", "Mali-T880"),
            ("Mali-T860", "Mali-T860"),
            ("Mali-T830", "Mali-T830"),
            ("Mali-T820", "Mali-T820"),
            ("Mali-T760", "Mali-T760"),
            ("Mali-T720", "Mali-T720"),
            ("Mali-T628", "Mali-T628"),
            ("Mali-T624", "Mali-T624"),
            ("Mali-T604", "Mali-T604"),
            ("Mali-450", "Mali-450"),
            ("Mali-400", "Mali-400"),
            // PowerVR / Imagination Entry & Legacy (checked after DXT/CXT/BXS)
            ("IMG BXM", "IMG BXM"),
            ("IMG BXE", "IMG BXE"),
            ("IMG GE", "IMG GE"),
            ("PowerVR GE", "PowerVR GE"),
            ("PowerVR GM", "PowerVR GM"),
            ("PowerVR GX", "PowerVR GX"),
            ("PowerVR G6", "PowerVR G6"),
            ("PowerVR Rogue", "PowerVR Rogue"),
            ("PowerVR SGX", "PowerVR SGX"),
            ("BXM-", "PowerVR BXM"),
            ("GE8320", "PowerVR GE8320"),
            ("GE8300", "PowerVR GE8300"),
            ("PowerVR", "PowerVR"),
            // Entry / Legacy Qualcomm SoCs
            ("SM7250", "SM7250 / SD 765G"),
            ("SM7225", "SM7225 / SD 750G"),
            ("SM7150", "SM7150 / SD 730G"),
            ("SM7125", "SM7125 / SD 720G"),
            ("SM6375", "SM6375 / SD 695"),
            ("SM6225", "SM6225 / SD 680"),
            ("SM6150", "SM6150 / SD 675"),
            ("SM6125", "SM6125 / SD 665"),
            ("SM6115", "SM6115 / SD 662"),
            ("SM4450", "SM4450 / SD 4 Gen 2"),
            ("SM4375", "SM4375 / SD 4 Gen 1"),
            ("SM4350", "SM4350 / SD 480"),
            ("SM4250", "SM4250 / SD 460"),
            ("SDM710", "SDM710 / SD 710"),
            ("SDM660", "SDM660 / SD 660"),
            ("SDM636", "SDM636 / SD 636"),
            ("SDM632", "SDM632 / SD 632"),
            ("SDM630", "SDM630 / SD 630"),
            ("SDM450", "SDM450 / SD 450"),
            ("SDM439", "SDM439 / SD 439"),
            ("SDM429", "SDM429 / SD 429"),
            ("MSM8998", "SD 835"),
            ("MSM8996", "SD 820/821"),
            ("MSM8976", "SD 652"),
            ("MSM8953", "SD 625"),
            ("MSM8940", "SD 435"),
            ("MSM8937", "SD 430"),
            ("MSM8917", "SD 425"),
            ("MSM8916", "SD 410"),
            // Entry / Legacy MediaTek SoCs
            ("MT6879", "Dimensity 7020/930"),
            ("MT6855", "Dimensity 930/7020"),
            ("MT6853", "Dimensity 720/800U"),
            ("MT6835", "Dimensity 6100+/6300"),
            ("MT6833", "Dimensity 700/810/6020"),
            ("MT6789", "Helio G99/G100"),
            ("MT6785", "Helio G90/G95"),
            ("MT6781", "Helio G96"),
            ("MT6779", "Helio P90/P95"),
            ("MT6771", "Helio P60/P70"),
            ("MT6769", "Helio G70/G80/G85"),
            ("MT6768", "Helio G85/G88"),
            ("MT6765", "Helio P35/G35/G37"),
            ("MT6763", "Helio P23"),
            ("MT6762", "Helio P22"),
            ("MT6761", "Helio A22"),
            ("MT6757", "Helio P20/P25"),
            ("MT6755", "Helio P10"),
            ("MT6753", "MT6753"),
            ("MT6750", "MT6750"),
            ("MT6739", "MT6739"),
            ("MT6737", "MT6737"),
            ("MT6580", "MT6580"),
            ("Helio G", "Helio G-series"),
            ("Helio P", "Helio P-series"),
            ("Helio A", "Helio A-series"),
            ("Helio X", "Helio X-series"),
            // Unisoc / Spreadtrum, Entry Exynos, Legacy Kirin
            ("Unisoc", "Unisoc"),
            ("Spreadtrum", "Spreadtrum"),
            ("UMS9620", "Unisoc T760/T820"),
            ("UMS9230", "Unisoc T606/T616"),
            ("UMS512", "Unisoc T610/T618"),
            ("SC9863", "Unisoc SC9863A"),
            ("SC9832", "Unisoc SC9832E"),
            ("Tiger T", "Unisoc Tiger"),
            ("T606", "Unisoc T606"),
            ("T610", "Unisoc T610"),
            ("T612", "Unisoc T612"),
            ("T616", "Unisoc T616"),
            ("T618", "Unisoc T618"),
            ("T620", "Unisoc T620"),
            ("T700", "Unisoc T700"),
            ("T760", "Unisoc T760"),
            ("T820", "Unisoc T820"),
            ("Exynos 1330", "Exynos 1330"),
            ("Exynos 1280", "Exynos 1280"),
            ("Exynos 9611", "Exynos 9611"),
            ("Exynos 9610", "Exynos 9610"),
            ("Exynos 880", "Exynos 880"),
            ("Exynos 850", "Exynos 850"),
            ("Exynos 7904", "Exynos 7904"),
            ("Exynos 7885", "Exynos 7885"),
            ("Exynos 7884", "Exynos 7884"),
            ("Exynos 7870", "Exynos 7870"),
            ("s5e8535", "Exynos 1330"),
            ("s5e8825", "Exynos 1280"),
            ("s5e3830", "Exynos 850"),
            ("Kirin 810", "Kirin 810"),
            ("Kirin 710", "Kirin 710"),
            ("Kirin 659", "Kirin 659"),
            ("Kirin 970", "Kirin 970"),
            ("Kirin 960", "Kirin 960"),
            ("hi6250", "Kirin 650/659"),
            ("hi3660", "Kirin 960")
        };

        // =====================================================================
        // DESKTOP / LAPTOP / HANDHELD PC GPU CATALOG
        // Evaluated in exact specificity order:
        //   1. Software renderers -> UltraLow
        //   2. Entry / Legacy GPUs & iGPUs -> UltraLow (or Mobile if strong 8c/12GB CPU)
        //   3. Mid-Range / Entry-Discrete GPUs -> Mobile
        //   4. Strong Modern iGPUs / Handheld APUs -> FlagshipOrPC (or Mobile on low-RAM/4c)
        //   5. Mainstream/High-End Discrete GPUs & Apple Silicon -> FlagshipOrPC
        // =====================================================================

        // Entry / legacy PC GPUs (checked BEFORE generic GeForce/Radeon/Intel tokens)
        private static readonly string[] DesktopUltraLowGpuTokens =
        {
            // NVIDIA ultra-low / legacy desktop & laptop GPUs
            "GT 210", "GT 220", "GT 240", "GT 310", "GT 320", "GT 330", "GT 420", "GT 430", "GT 440",
            "GT 520", "GT 530", "GT 545", "GT 610", "GT 620", "GT 630", "GT 640",
            "GT 710", "GT 720", "GT 730", "GT 740",
            "GeForce 210", "GeForce 310", "GeForce 405", "GeForce 510", "GeForce 605", "GeForce 610", "GeForce 705",
            "GeForce 820M", "GeForce 825M", "GeForce 830M", "GeForce 840M",
            "GeForce 910M", "GeForce 920M", "GeForce 920MX", "GeForce 930M", "GeForce 930MX", "GeForce 940M", "GeForce 940MX",
            "GT 610M", "GT 620M", "GT 630M", "GT 635M", "GT 640M", "GT 650M",
            "GT 710M", "GT 720M", "GT 730M", "GT 735M", "GT 740M", "GT 745M", "GT 750M", "GT 755M",
            "MX110", "MX130", "MX150", "MX230", "MX250",
            "NVS 300", "NVS 310", "NVS 315", "NVS 510", "NVS 4200M", "NVS 5200M", "NVS 5400M",
            "Quadro 410", "Quadro 600", "Quadro K420", "Quadro K600", "Quadro K620", "Quadro P400",
            "NVIDIA ION",
            // AMD ultra-low / legacy iGPUs & entry cards
            "Radeon R2", "Radeon R3", "Radeon R4", "Radeon R5", "Radeon R6",
            "Radeon R7 240", "Radeon R7 250", "Radeon R7 M260", "Radeon R7 M265", "Radeon R7 M340", "Radeon R7 M360", "Radeon R7 M440", "Radeon R7 M445",
            "Radeon Vega 3", "Radeon(TM) Vega 3", "Vega 3",
            "Radeon 520", "Radeon 530", "Radeon 535", "Radeon 610", "Radeon 620", "Radeon 625", "Radeon 630",
            "FirePro 2270", "FirePro 2460",
            // Intel legacy HD / UHD 6xx / GMA iGPUs
            "HD Graphics 2000", "HD Graphics 2500", "HD Graphics 3000",
            "HD Graphics 4000", "HD Graphics 4200", "HD Graphics 4400", "HD Graphics 4600",
            "HD Graphics 500", "HD Graphics 505", "HD Graphics 510", "HD Graphics 515", "HD Graphics 520", "HD Graphics 530",
            "HD Graphics 5300", "HD Graphics 5500", "HD Graphics 5600", "HD Graphics 6000",
            "HD Graphics 610", "HD Graphics 615", "HD Graphics 620", "HD Graphics 630",
            "UHD Graphics 600", "UHD Graphics 605", "UHD Graphics 610", "UHD Graphics 615",
            "UHD Graphics 617", "UHD Graphics 620", "UHD Graphics 630", "UHD Graphics 710",
            "Iris Graphics 540", "Iris Graphics 550", "Iris Graphics 6100", "Iris Pro 5200",
            "Intel(R) HD Graphics", "Intel HD Graphics", "Mesa Intel(R) HD",
            "Intel(R) GMA", "Intel GMA", "GMA 3150", "GMA 4500"
        };

        // Entry-discrete / older mid-range PC GPUs -> Mobile profile (balanced optimization without heavy over-stripping)
        private static readonly string[] DesktopEntryDiscreteTokens =
        {
            // NVIDIA entry-discrete & legacy mid-range
            "GT 1030", "MX330", "MX350", "MX450", "MX550", "MX570",
            "GTX 460", "GTX 465", "GTX 470", "GTX 480",
            "GTX 550", "GTX 560", "GTX 570", "GTX 580", "GTX 590",
            "GTX 650", "GTX 660", "GTX 660M", "GTX 670M", "GTX 675M",
            "GTX 745", "GTX 750", "GTX 760M", "GTX 765M", "GTX 770M",
            "GTX 850M", "GTX 860M", "GTX 870M", "GTX 950M", "GTX 960M",
            "Quadro P600", "Quadro P620", "Quadro T400", "Quadro T500", "Quadro T600",
            "NVIDIA T400", "NVIDIA T500", "NVIDIA T600",
            // AMD entry-discrete & older mid-range
            "RX 540", "RX 550", "RX 560", "RX 460", "RX 6300", "RX 6400", "RX 6500M",
            "Radeon 540", "Radeon 550", "Radeon 560",
            "R7 260", "R7 265", "R7 360", "R7 370",
            "R9 270", "R9 270X", "R9 280", "R9 370", "R9 M",
            "HD 7750", "HD 7770", "HD 7790", "HD 7850", "HD 7870", "HD 7950", "HD 7970",
            "Radeon Pro WX 2100", "Radeon Pro WX 3100", "Radeon Pro WX 3200", "Radeon Pro 555", "Radeon Pro 560",
            // Intel entry Arc & UHD 730-770 desktop iGPU
            "Arc A310", "Arc A350M", "Arc A370M", "Arc A380",
            "UHD Graphics 770", "UHD Graphics 750", "UHD Graphics 730"
        };

        // High-performance modern iGPUs & handheld APUs (FlagshipOrPC on >=6c & >=12GB, Mobile otherwise)
        private static readonly string[] DesktopModernIgpuTokens =
        {
            "Radeon 8060S", "Radeon 8050S", "Radeon 890M", "Radeon 880M",
            "Radeon 780M", "Radeon 760M", "Radeon 740M",
            "Radeon 680M", "Radeon 660M",
            "Arc 140V", "Arc 130V", "Arc 140T", "Arc 130T", "Arc(TM) Graphics", "Intel(R) Arc(TM) Graphics",
            "VanGogh", "Steam Deck", "AMD Custom GPU", "Radeon 610M",
            "Iris(R) Xe", "Iris Xe", "Iris(R) Plus", "Iris Plus",
            "Vega 11", "Vega 10", "Vega 9", "Vega 8", "Vega 7", "Vega 6",
            "Radeon(TM) Graphics", "Radeon Graphics"
        };

        // Mainstream & high-end discrete PC GPUs & Apple Silicon -> FlagshipOrPC
        private static readonly string[] DesktopHighEndDiscreteTokens =
        {
            // Apple Silicon (M1..M5)
            "Apple M5", "Apple M4", "Apple M3", "Apple M2", "Apple M1",
            // NVIDIA GeForce RTX 20/30/40/50, GTX 16/10/9xx/770+, Workstation RTX/A/L/TITAN
            "RTX 5090", "RTX 5080", "RTX 5070", "RTX 5060", "RTX 5050",
            "RTX 4090", "RTX 4080", "RTX 4070", "RTX 4060", "RTX 4050",
            "RTX 3090", "RTX 3080", "RTX 3070", "RTX 3060", "RTX 3050",
            "RTX 2080", "RTX 2070", "RTX 2060", "RTX 2050",
            "RTX PRO", "RTX A", "Quadro RTX", "RTX ",
            "GTX 1660", "GTX 1650", "GTX 1630",
            "GTX 1080", "GTX 1070", "GTX 1060", "GTX 1050",
            "GTX 980", "GTX 970", "GTX 960", "GTX 950",
            "GTX 780", "GTX 770", "GTX 760", "GTX 680", "GTX 670",
            "TITAN", "Quadro P1000", "Quadro P2000", "Quadro P4000", "Quadro P5000", "Quadro P6000",
            "NVIDIA T1000", "NVIDIA T1200", "NVIDIA T2000",
            "NVIDIA A2000", "NVIDIA A3000", "NVIDIA A4000", "NVIDIA A4500", "NVIDIA A5000", "NVIDIA A5500", "NVIDIA A6000",
            "NVIDIA L4", "NVIDIA L40",
            // AMD Radeon RX 9000 / 7000 / 6000 / 5000 / 570-590 / 470-480 / Vega / VII / Pro W
            "RX 9070", "RX 9060", "RX 9050",
            "RX 7900", "RX 7800", "RX 7700", "RX 7600", "RX 7650", "RX 7700S", "RX 7600S", "RX 7600M",
            "RX 6950", "RX 6900", "RX 6850", "RX 6800", "RX 6750", "RX 6700", "RX 6650", "RX 6600", "RX 6500",
            "RX 5700", "RX 5600", "RX 5500", "RX 5300",
            "RX 590", "RX 580", "RX 570", "RX 480", "RX 470",
            "RX Vega", "Radeon VII", "Radeon Pro W", "R9 Fury", "R9 Nano", "R9 390", "R9 380", "R9 290",
            // Intel Arc Battlemage & Alchemist mid/high-end
            "Arc B580", "Arc B570", "Arc B770", "Arc B750",
            "Arc A770", "Arc A750", "Arc A580", "Arc A570M", "Arc A550M", "Arc A530M", "Arc Pro A",
            // Generic discrete fallbacks (safe because ultra-low & entry discrete were checked first!)
            "GeForce", "Radeon RX", "Intel Arc", "Intel(R) Arc"
        };

        internal static void CountModpackWeight(out int totalMods, out int heavyMods)
        {
            int total = 0;
            int heavy = 0;
            try
            {
                Mod[] mods = ModLoader.Mods;
                if (mods != null)
                {
                    for (int i = 0; i < mods.Length; i++)
                    {
                        string name = mods[i]?.Name;
                        if (string.IsNullOrEmpty(name) || string.Equals(name, "ModLoader", StringComparison.Ordinal))
                            continue;
                        total++;
                    }
                }

                for (int i = 0; i < HeavyModNames.Length; i++)
                {
                    if (ModLoader.HasMod(HeavyModNames[i]))
                        heavy++;
                }
            }
            catch (Exception)
            {
                total = 0;
                heavy = 0;
            }

            totalMods = total;
            heavyMods = heavy;
        }

        internal static DetectionResult DetectDesktopPC()
        {
            int cores = Math.Max(1, Environment.ProcessorCount);
            long physBytes = TryReadDesktopPhysicalRamBytes();
            double gib = physBytes > 0 ? physBytes / (1024.0 * 1024.0 * 1024.0) : 0.0;

            FnaLogClues fna = TryReadAuthoritativeFnaLogClues();
            string adapterDesc = TryReadGraphicsAdapterDescription();
            string gpuProbe = JoinNonEmpty(adapterDesc, fna.Renderer, fna.GpuProfileLine);
            RendererBackendKind renderer = DetectRendererBackend(fna, gpuProbe, isMobile: false, isIos: false);
            string shortGpu = ExtractShortGpuLabel(adapterDesc, fna.Renderer);

            return ClassifyDesktopPC(gpuProbe, shortGpu, renderer, cores, gib);
        }

        internal static DetectionResult ClassifyDesktopPC(
            string gpuProbe,
            string shortGpu,
            RendererBackendKind renderer,
            int cores,
            double gib)
        {
            cores = Math.Max(1, cores);
            string probe = NormalizeGpuProbe(gpuProbe);

            DetectionResult res = new()
            {
                Tier = DeviceProfileMode.FlagshipOrPC,
                GpuFamily = GpuFamilyKind.DesktopGpu,
                CpuTier = cores <= 2 ? CpuTierKind.Low : (cores <= 4 ? CpuTierKind.Mid : CpuTierKind.High),
                Renderer = renderer,
                IsFillRateSensitiveGpu = false,
                IsHighDrawCallOverheadRenderer = renderer == RendererBackendKind.Software,
                IsWeakCpu = cores <= 2,
                CpuMaxMhz = 0,
                HasBigCores = cores > 2,
                PhysicalRamGiB = (float)gib
            };

            // 1. Software / VM renderers -> always UltraLow
            if (renderer == RendererBackendKind.Software || ContainsAnyBounded(probe, SoftwareRendererTokens))
            {
                res.Tier = DeviceProfileMode.UltraLow;
                res.GpuFamily = GpuFamilyKind.Software;
                res.Renderer = RendererBackendKind.Software;
                res.IsFillRateSensitiveGpu = true;
                res.IsHighDrawCallOverheadRenderer = true;
                res.IsWeakCpu = cores <= 4;
                if (cores <= 4)
                    res.CpuTier = CpuTierKind.Low;
                res.Summary = string.IsNullOrEmpty(shortGpu)
                    ? "PC Software Renderer"
                    : $"PC Software ({shortGpu})";
                return res;
            }

            // 2. Entry / legacy PC GPUs & old Intel HD / UHD 6xx / Radeon HD iGPUs (checked BEFORE generic GeForce/Radeon!)
            bool isGenericUhd = ContainsTokenBounded(probe, "UHD Graphics") &&
                                !ContainsTokenBounded(probe, "UHD Graphics 770") &&
                                !ContainsTokenBounded(probe, "UHD Graphics 750") &&
                                !ContainsTokenBounded(probe, "UHD Graphics 730");
            bool isLegacyRadeonHd = probe.Contains("Radeon HD", StringComparison.OrdinalIgnoreCase) &&
                                    !ContainsAnyBounded(probe, DesktopEntryDiscreteTokens);

            if (ContainsAnyBounded(probe, DesktopUltraLowGpuTokens) || isGenericUhd || isLegacyRadeonHd)
            {
                res.IsFillRateSensitiveGpu = true;
                res.IsHighDrawCallOverheadRenderer = renderer == RendererBackendKind.OpenGL || renderer == RendererBackendKind.GLES;
                if (cores >= 8 && gib >= 11.5)
                {
                    // Strong desktop CPU paired with legacy/basic iGPU (e.g. i7 + UHD 630)
                    res.Tier = DeviceProfileMode.Mobile;
                    res.CpuTier = CpuTierKind.Mid;
                    res.IsWeakCpu = false;
                    res.Summary = string.IsNullOrEmpty(shortGpu) ? "PC Entry iGPU" : $"PC Entry ({shortGpu})";
                }
                else
                {
                    res.Tier = DeviceProfileMode.UltraLow;
                    res.CpuTier = cores <= 4 ? CpuTierKind.Low : CpuTierKind.Mid;
                    res.IsWeakCpu = cores <= 4;
                    res.Summary = string.IsNullOrEmpty(shortGpu) ? "PC Legacy GPU" : $"PC Legacy ({shortGpu})";
                }
                return res;
            }

            // 3. Entry-discrete / older mid-range PC GPUs & UHD 730-770 -> Mobile
            if (ContainsAnyBounded(probe, DesktopEntryDiscreteTokens))
            {
                res.Tier = DeviceProfileMode.Mobile;
                res.IsFillRateSensitiveGpu = true;
                res.CpuTier = cores <= 2 ? CpuTierKind.Low : (cores <= 6 ? CpuTierKind.Mid : CpuTierKind.High);
                res.IsWeakCpu = cores <= 2;
                res.Summary = string.IsNullOrEmpty(shortGpu) ? "PC Entry Discrete" : $"PC Entry-Discrete ({shortGpu})";
                return res;
            }

            // 4. Modern iGPUs & handheld APUs (Radeon 680M-890M, Iris Xe, Arc iGPU, Steam Deck, Vega 6-11)
            if (ContainsAnyBounded(probe, DesktopModernIgpuTokens))
            {
                bool isTopHandheldOrIgpu =
                    ContainsTokenBounded(probe, "Radeon 8060S") ||
                    ContainsTokenBounded(probe, "Radeon 8050S") ||
                    ContainsTokenBounded(probe, "Radeon 890M") ||
                    ContainsTokenBounded(probe, "Radeon 880M") ||
                    ContainsTokenBounded(probe, "Radeon 780M") ||
                    ContainsTokenBounded(probe, "Radeon 760M") ||
                    ContainsTokenBounded(probe, "Radeon 680M") ||
                    ContainsTokenBounded(probe, "Arc 140V") ||
                    ContainsTokenBounded(probe, "Arc 130V") ||
                    ContainsTokenBounded(probe, "Arc 140T") ||
                    ContainsTokenBounded(probe, "Arc 130T");

                res.IsFillRateSensitiveGpu = !isTopHandheldOrIgpu;
                if (isTopHandheldOrIgpu || (cores >= 6 && (gib <= 0.0 || gib >= 11.5)))
                {
                    res.Tier = DeviceProfileMode.FlagshipOrPC;
                    res.Summary = string.IsNullOrEmpty(shortGpu) ? "PC Modern iGPU" : $"PC Modern iGPU ({shortGpu})";
                }
                else
                {
                    res.Tier = DeviceProfileMode.Mobile;
                    res.CpuTier = cores <= 4 ? CpuTierKind.Mid : res.CpuTier;
                    res.IsWeakCpu = cores <= 2;
                    res.Summary = string.IsNullOrEmpty(shortGpu) ? "PC Integrated GPU" : $"PC iGPU ({shortGpu})";
                }
                return res;
            }

            // 5. Mainstream & high-end discrete GPUs + Apple Silicon -> FlagshipOrPC
            if (ContainsAnyBounded(probe, DesktopHighEndDiscreteTokens))
            {
                bool isAppleSilicon = probe.Contains("Apple M", StringComparison.OrdinalIgnoreCase);
                res.Tier = DeviceProfileMode.FlagshipOrPC;
                res.GpuFamily = isAppleSilicon ? GpuFamilyKind.Apple : GpuFamilyKind.DesktopGpu;
                res.IsFillRateSensitiveGpu = false;
                res.Summary = string.IsNullOrEmpty(shortGpu)
                    ? (isAppleSilicon ? "macOS Apple Silicon" : "Desktop PC")
                    : $"PC ({shortGpu})";
                return res;
            }

            // 6. Fallback when GPU string is masked (e.g. \\.\DISPLAY1)
            if (cores <= 2 || (gib > 0.0 && gib < 5.5))
            {
                res.Tier = DeviceProfileMode.UltraLow;
                res.CpuTier = CpuTierKind.Low;
                res.IsWeakCpu = true;
                res.IsFillRateSensitiveGpu = true;
                res.Summary = gib > 0.0 ? $"PC Low-Spec ({cores}c/{gib:0.0} GiB)" : $"PC Low-Spec ({cores}c)";
            }
            else if (cores <= 4 && gib > 0.0 && gib < 8.5)
            {
                res.Tier = DeviceProfileMode.Mobile;
                res.CpuTier = CpuTierKind.Mid;
                res.Summary = $"PC Mid ({cores}c/{gib:0.0} GiB)";
            }
            else
            {
                res.Tier = DeviceProfileMode.FlagshipOrPC;
                res.Summary = !string.IsNullOrEmpty(shortGpu)
                    ? $"PC ({shortGpu})"
                    : (gib > 0.0 ? $"Desktop PC ({cores}c/{gib:0.0} GiB)" : "Desktop PC");
            }

            return res;
        }

        internal static DetectionResult DetectIOS()
        {
            long availBytes = TryReadGcMemoryBytes();
            double gib = availBytes / (1024.0 * 1024.0 * 1024.0);

            DetectionResult res = new()
            {
                GpuFamily = GpuFamilyKind.Apple,
                Renderer = RendererBackendKind.Metal,
                IsHighDrawCallOverheadRenderer = false,
                PhysicalRamGiB = (float)gib,
                HasBigCores = true
            };

            if (availBytes > 0 && gib < 3.2)
            {
                res.Tier = DeviceProfileMode.UltraLow;
                res.CpuTier = CpuTierKind.Low;
                res.IsFillRateSensitiveGpu = true;
                res.IsWeakCpu = true;
                res.Summary = $"iOS Low-RAM ({gib:0.0} GiB)";
            }
            else if (availBytes > 0 && gib >= 7.5)
            {
                res.Tier = DeviceProfileMode.FlagshipOrPC;
                res.CpuTier = CpuTierKind.High;
                res.IsFillRateSensitiveGpu = false;
                res.IsWeakCpu = false;
                res.Summary = $"iOS Flagship Metal ({gib:0.0} GiB)";
            }
            else
            {
                // Covers 4-6 GB iPhones safely against iOS Jetsam OOM limits
                res.Tier = DeviceProfileMode.Mobile;
                res.CpuTier = CpuTierKind.Mid;
                res.IsFillRateSensitiveGpu = false;
                res.IsWeakCpu = false;
                res.Summary = availBytes > 0 ? $"iOS Metal ({gib:0.0} GiB)" : "iOS Metal";
            }

            return res;
        }

        internal static DetectionResult DetectAndroid()
        {
            long realPhysicalBytes = TryReadProcMemInfoTotalBytes();
            double gib = realPhysicalBytes > 0 ? realPhysicalBytes / (1024.0 * 1024.0 * 1024.0) : 0.0;

            FnaLogClues fna = TryReadAuthoritativeFnaLogClues();
            ArmCpuTopology topo = ProbeAndroidCpuTopology(out string cpuInfoText);
            string hwCorpus = CollectAndroidHardwareCorpus(fna, cpuInfoText);
            string launcherRecTier = ReadEnv("TML_PERF_RECOMMENDED_TIER").ToLowerInvariant();
            RendererBackendKind renderer = DetectRendererBackend(fna, hwCorpus, isMobile: true, isIos: false);

            return ClassifyAndroid(
                hwCorpus,
                renderer,
                topo,
                gib,
                launcherRecTier,
                Environment.ProcessorCount,
                Environment.Is64BitProcess);
        }

        internal static DetectionResult ClassifyAndroid(
            string hwCorpus,
            RendererBackendKind renderer,
            ArmCpuTopology topo,
            double gib,
            string launcherRecTier,
            int cores,
            bool is64Bit)
        {
            cores = Math.Max(1, cores);
            string corpus = NormalizeGpuProbe(hwCorpus);
            launcherRecTier = (launcherRecTier ?? string.Empty).Trim().ToLowerInvariant();

            DeviceProfileMode detectedTier = DeviceProfileMode.Mobile;
            string reason = gib > 0.0 ? $"Android Mobile ({gib:0.0} GiB)" : "Android Mobile";
            bool matched = false;

            // 1. Software renderer always wins -> UltraLow
            if (renderer == RendererBackendKind.Software || ContainsAnyBounded(corpus, SoftwareRendererTokens))
            {
                detectedTier = DeviceProfileMode.UltraLow;
                reason = "Android Software Renderer";
                matched = true;
            }

            // 2. Ordered digit-bounded matching: Flagship -> Mid-Range -> UltraLow
            if (!matched && !string.IsNullOrEmpty(corpus))
            {
                for (int i = 0; i < AndroidFlagshipTokens.Length; i++)
                {
                    if (ContainsTokenBounded(corpus, AndroidFlagshipTokens[i].Token))
                    {
                        detectedTier = DeviceProfileMode.FlagshipOrPC;
                        reason = $"Android Flagship ({AndroidFlagshipTokens[i].Label})";
                        matched = true;
                        break;
                    }
                }

                if (!matched)
                {
                    for (int i = 0; i < AndroidMidMobileTokens.Length; i++)
                    {
                        if (ContainsTokenBounded(corpus, AndroidMidMobileTokens[i].Token))
                        {
                            detectedTier = DeviceProfileMode.Mobile;
                            reason = $"Android Mobile ({AndroidMidMobileTokens[i].Label})";
                            matched = true;
                            break;
                        }
                    }
                }

                if (!matched)
                {
                    for (int i = 0; i < AndroidUltraLowTokens.Length; i++)
                    {
                        if (ContainsTokenBounded(corpus, AndroidUltraLowTokens[i].Token))
                        {
                            detectedTier = DeviceProfileMode.UltraLow;
                            reason = $"Android Entry ({AndroidUltraLowTokens[i].Label})";
                            matched = true;
                            break;
                        }
                    }
                }
            }

            // 3. Consult tML Pocket Launcher's native EGL/SoC/ABI tier recommendation when available
            if (!matched && !string.IsNullOrEmpty(launcherRecTier))
            {
                if (launcherRecTier == "low")
                {
                    detectedTier = DeviceProfileMode.UltraLow;
                    reason = "Android Entry (Launcher: low)";
                    matched = true;
                }
                else if (launcherRecTier == "flagship")
                {
                    detectedTier = DeviceProfileMode.FlagshipOrPC;
                    reason = "Android Flagship (Launcher: flagship)";
                    matched = true;
                }
                else if (launcherRecTier == "high")
                {
                    if (topo.HasPrimeCores && topo.MaxMhz >= 2850 && gib >= 7.5 && cores >= 8)
                    {
                        detectedTier = DeviceProfileMode.FlagshipOrPC;
                        reason = $"Android Flagship (Launcher: high, {topo.MaxMhz}MHz/{gib:0.0} GiB)";
                    }
                    else
                    {
                        detectedTier = DeviceProfileMode.Mobile;
                        reason = "Android Mobile (Launcher: high)";
                    }
                    matched = true;
                }
                else if (launcherRecTier == "mid")
                {
                    if (gib > 0.0 && gib < 5.8)
                    {
                        detectedTier = DeviceProfileMode.UltraLow;
                        reason = $"Android Low-RAM ({gib:0.0} GiB)";
                    }
                    else
                    {
                        detectedTier = DeviceProfileMode.Mobile;
                        reason = "Android Mobile (Launcher: mid)";
                    }
                    matched = true;
                }
            }
            else if (matched && detectedTier == DeviceProfileMode.Mobile && launcherRecTier == "low")
            {
                detectedTier = DeviceProfileMode.UltraLow;
                reason = $"{reason} [Launcher: low]";
            }

            // 4. Fallback using real ARM64 CPU topology + physical RAM when GPU/SoC tokens are masked
            if (!matched)
            {
                if (topo.HasPrimeCores && topo.MaxMhz >= 2850 && gib >= 7.5 && cores >= 8)
                {
                    detectedTier = DeviceProfileMode.FlagshipOrPC;
                    reason = $"Android Flagship CPU ({topo.MaxMhz}MHz/{gib:0.0} GiB)";
                }
                else if (!is64Bit ||
                         cores <= 4 ||
                         (topo.HasLittleCores && !topo.HasBigCores && !topo.HasPrimeCores) ||
                         (topo.MaxMhz > 0 && topo.MaxMhz <= 2050) ||
                         (gib > 0.0 && gib < 5.8))
                {
                    detectedTier = DeviceProfileMode.UltraLow;
                    reason = topo.MaxMhz > 0
                        ? $"Android Entry ({topo.MaxMhz}MHz/{gib:0.0} GiB)"
                        : (gib > 0.0 ? $"Android Low-RAM ({gib:0.0} GiB)" : "Android Entry");
                }
                else if (gib >= 13.5 && cores >= 8)
                {
                    detectedTier = DeviceProfileMode.FlagshipOrPC;
                    reason = $"Android Flagship RAM ({gib:0.0} GiB)";
                }
            }

            // 5. GPU family classification
            GpuFamilyKind gpu = GpuFamilyKind.Unknown;
            if (renderer == RendererBackendKind.Software || ContainsAnyBounded(corpus, SoftwareRendererTokens))
            {
                gpu = GpuFamilyKind.Software;
                detectedTier = DeviceProfileMode.UltraLow;
            }
            else if (corpus.Contains("PowerVR", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("IMG ", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("BXM-", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("GE83", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("SC9863", StringComparison.OrdinalIgnoreCase))
            {
                gpu = GpuFamilyKind.PowerVR;
            }
            else if (corpus.Contains("Mali", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("Immortalis", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("MT6", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("Dimensity", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("Helio", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("Unisoc", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("UMS9", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("UMS512", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("SC9832", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("Spreadtrum", StringComparison.OrdinalIgnoreCase))
            {
                gpu = GpuFamilyKind.Mali;
            }
            else if (corpus.Contains("Adreno", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("Turnip", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("Qualcomm", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("SM8", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("SM7", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("SM6", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("SM4", StringComparison.OrdinalIgnoreCase) ||
                     corpus.Contains("SDM", StringComparison.OrdinalIgnoreCase))
            {
                gpu = GpuFamilyKind.Adreno;
            }

            // 6. CPU tier classification using real ARM64 CPU part IDs + cpufreq max MHz + ABI/RAM
            bool littleOnly = topo.HasLittleCores && !topo.HasBigCores && !topo.HasPrimeCores;
            bool lowClock = topo.MaxMhz > 0 && topo.MaxMhz <= 2100;
            bool highClockPrime = topo.HasPrimeCores || (topo.MaxMhz >= 2850 && topo.HasBigCores);

            CpuTierKind cpu;
            if (!is64Bit ||
                cores <= 4 ||
                launcherRecTier == "low" ||
                detectedTier == DeviceProfileMode.UltraLow ||
                littleOnly ||
                (lowClock && !topo.HasPrimeCores) ||
                (gib > 0.0 && gib < 4.5) ||
                corpus.Contains("Helio G", StringComparison.OrdinalIgnoreCase) ||
                corpus.Contains("MT67", StringComparison.OrdinalIgnoreCase))
            {
                cpu = CpuTierKind.Low;
            }
            else if (detectedTier == DeviceProfileMode.FlagshipOrPC ||
                     launcherRecTier == "flagship" ||
                     highClockPrime ||
                     (cores >= 8 && gib >= 11.5 && !lowClock))
            {
                cpu = CpuTierKind.High;
            }
            else
            {
                cpu = CpuTierKind.Mid;
            }

            bool isFlagshipMaliOrImmortalis =
                detectedTier == DeviceProfileMode.FlagshipOrPC &&
                (corpus.Contains("Immortalis", StringComparison.OrdinalIgnoreCase) ||
                 ContainsTokenBounded(corpus, "Mali-G925") ||
                 ContainsTokenBounded(corpus, "Mali-G720"));
            bool isFlagshipPowerVr =
                ContainsTokenBounded(corpus, "PowerVR DXT") ||
                ContainsTokenBounded(corpus, "IMG DXT") ||
                ContainsTokenBounded(corpus, "PowerVR CXT") ||
                ContainsTokenBounded(corpus, "IMG CXT");
            bool isFlagshipXclipse =
                ContainsTokenBounded(corpus, "Xclipse 960") ||
                ContainsTokenBounded(corpus, "Xclipse 950") ||
                ContainsTokenBounded(corpus, "Xclipse 940") ||
                ContainsTokenBounded(corpus, "Xclipse 920");
            bool isEntryMaleoon = ContainsTokenBounded(corpus, "Maleoon 910");

            bool fillRateSensitive =
                gpu == GpuFamilyKind.Software ||
                (gpu == GpuFamilyKind.PowerVR && !isFlagshipPowerVr) ||
                (gpu == GpuFamilyKind.Mali && !isFlagshipMaliOrImmortalis) ||
                isEntryMaleoon ||
                (detectedTier == DeviceProfileMode.UltraLow && !isFlagshipXclipse);

            bool highDrawOverhead =
                renderer == RendererBackendKind.GLES ||
                renderer == RendererBackendKind.ANGLE ||
                renderer == RendererBackendKind.OpenGL ||
                renderer == RendererBackendKind.Software;

            return new DetectionResult
            {
                Tier = detectedTier,
                Summary = reason,
                GpuFamily = gpu,
                CpuTier = cpu,
                Renderer = renderer,
                IsFillRateSensitiveGpu = fillRateSensitive,
                IsHighDrawCallOverheadRenderer = highDrawOverhead,
                IsWeakCpu = cpu == CpuTierKind.Low,
                CpuMaxMhz = topo.MaxMhz,
                HasBigCores = topo.HasBigCores || topo.HasPrimeCores,
                PhysicalRamGiB = (float)gib
            };
        }

        internal static RendererBackendKind DetectRendererBackend(FnaLogClues fna, string hwCorpus, bool isMobile, bool isIos)
        {
            if (isIos)
                return RendererBackendKind.Metal;

            string driverEnv = ReadEnv("FNA3D_FORCE_DRIVER");
            if (string.IsNullOrEmpty(driverEnv))
                driverEnv = ReadEnv("TML_FNA3D_DRIVER");
            if (string.IsNullOrEmpty(driverEnv))
                driverEnv = ReadEnv("TML_RENDERER");
            string gles3Env = ReadEnv("FNA3D_OPENGL_FORCE_ES3");
            string mojoProfileEnv = ReadEnv("FNA3D_MOJOSHADER_PROFILE");
            string openglDriverEnv = ReadEnv("FNA3D_OPENGL_DRIVER");
            string openglLibEnv = ReadEnv("FNA3D_OPENGL_LIBRARY");

            string rendererText = JoinNonEmpty(fna.Renderer, fna.GpuProfileLine, hwCorpus);
            if (ContainsAnyBounded(rendererText, SoftwareRendererTokens))
                return RendererBackendKind.Software;

            if (rendererText.Contains("ANGLE", StringComparison.OrdinalIgnoreCase) ||
                driverEnv.Contains("ANGLE", StringComparison.OrdinalIgnoreCase) ||
                openglDriverEnv.Contains("ANGLE", StringComparison.OrdinalIgnoreCase) ||
                openglLibEnv.Contains("ANGLE", StringComparison.OrdinalIgnoreCase))
            {
                return RendererBackendKind.ANGLE;
            }

            // Authoritative FNA3D Driver / Backend line beats generic corpus substrings
            string primary = JoinNonEmpty(fna.Backend, fna.Driver, driverEnv, mojoProfileEnv);
            if (primary.Contains("SDLGPU", StringComparison.OrdinalIgnoreCase) ||
                primary.Contains("SDL_GPU", StringComparison.OrdinalIgnoreCase))
            {
                if (OperatingSystem.IsMacOS())
                    return RendererBackendKind.Metal;
                if (OperatingSystem.IsWindows() && !isMobile)
                    return RendererBackendKind.Direct3D;
                return RendererBackendKind.Vulkan;
            }

            if (primary.Contains("Vulkan", StringComparison.OrdinalIgnoreCase) ||
                primary.Contains("MoltenVK", StringComparison.OrdinalIgnoreCase) ||
                rendererText.Contains("Turnip", StringComparison.OrdinalIgnoreCase) ||
                rendererText.Contains("Backend=Vulkan", StringComparison.OrdinalIgnoreCase))
            {
                return RendererBackendKind.Vulkan;
            }

            if (primary.Contains("Metal", StringComparison.OrdinalIgnoreCase))
                return RendererBackendKind.Metal;

            if (primary.Contains("D3D11", StringComparison.OrdinalIgnoreCase) ||
                primary.Contains("D3D12", StringComparison.OrdinalIgnoreCase) ||
                primary.Contains("Direct3D", StringComparison.OrdinalIgnoreCase) ||
                primary.Contains("DXVK", StringComparison.OrdinalIgnoreCase))
            {
                return RendererBackendKind.Direct3D;
            }

            if (gles3Env == "1" || gles3Env.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                primary.Contains("OpenGL ES", StringComparison.OrdinalIgnoreCase) ||
                primary.Contains("GLES", StringComparison.OrdinalIgnoreCase) ||
                primary.Contains("GL4ES", StringComparison.OrdinalIgnoreCase))
            {
                return RendererBackendKind.GLES;
            }

            if (primary.Contains("OpenGL", StringComparison.OrdinalIgnoreCase))
                return isMobile ? RendererBackendKind.GLES : RendererBackendKind.OpenGL;

            if (!isMobile)
            {
                if (OperatingSystem.IsMacOS())
                    return RendererBackendKind.Metal;
                if (OperatingSystem.IsWindows())
                    return RendererBackendKind.Direct3D;
                return RendererBackendKind.OpenGL;
            }

            return RendererBackendKind.Unknown;
        }

        private static ArmCpuTopology ProbeAndroidCpuTopology(out string cpuInfoSummary)
        {
            ArmCpuTopology topo = default;
            var summaryLines = new List<string>(6);

            try
            {
                if (File.Exists("/proc/cpuinfo"))
                {
                    using var fs = new FileStream("/proc/cpuinfo", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var sr = new StreamReader(fs);
                    int currentImpl = 0;
                    string line;
                    int lines = 0;
                    while ((line = sr.ReadLine()) != null && lines++ < 420)
                    {
                        if (line.StartsWith("Hardware", StringComparison.OrdinalIgnoreCase) ||
                            line.StartsWith("Model", StringComparison.OrdinalIgnoreCase) ||
                            line.StartsWith("SoC", StringComparison.OrdinalIgnoreCase))
                        {
                            string trimmed = line.Trim();
                            if (summaryLines.Count < 6)
                                summaryLines.Add(trimmed);
                            continue;
                        }

                        if (line.StartsWith("CPU implementer", StringComparison.OrdinalIgnoreCase))
                        {
                            currentImpl = ParseHexAfterColon(line);
                        }
                        else if (line.StartsWith("CPU part", StringComparison.OrdinalIgnoreCase))
                        {
                            int part = ParseHexAfterColon(line);
                            ClassifyArmCpuPart(currentImpl, part, ref topo);
                        }
                    }
                }
            }
            catch (Exception)
            {
                summaryLines.Clear();
            }

            // Probe per-core max frequency (kHz -> MHz) across up to 16 logical CPUs
            int maxKhz = 0;
            int minKhz = int.MaxValue;
            try
            {
                int probeCores = Math.Clamp(Environment.ProcessorCount, 1, 16);
                for (int c = 0; c < probeCores; c++)
                {
                    string path = $"/sys/devices/system/cpu/cpu{c}/cpufreq/cpuinfo_max_freq";
                    if (!File.Exists(path))
                        continue;

                    string raw = ReadSmallFile(path, 32);
                    if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int khz) && khz > 100000)
                    {
                        if (khz > maxKhz) maxKhz = khz;
                        if (khz < minKhz) minKhz = khz;
                    }
                }
            }
            catch (Exception)
            {
                maxKhz = 0;
            }

            if (maxKhz > 0)
            {
                topo.MaxMhz = maxKhz / 1000;
                if (minKhz < int.MaxValue && maxKhz > minKhz + 300000)
                    topo.BigClusterCount = 2;
            }

            cpuInfoSummary = summaryLines.Count > 0 ? string.Join(" | ", summaryLines) : string.Empty;
            return topo;
        }

        private static void ClassifyArmCpuPart(int implementer, int part, ref ArmCpuTopology topo)
        {
            if (part <= 0)
                return;

            // ARM (0x41)
            if (implementer == 0x41 || implementer == 0)
            {
                switch (part)
                {
                    case 0xd44: // Cortex-X1
                    case 0xd48: // Cortex-X2
                    case 0xd4e: // Cortex-X3
                    case 0xd82: // Cortex-X4
                    case 0xd85: // Cortex-X925
                    case 0xd8e: // Cortex-X930 / Neoverse
                        topo.HasPrimeCores = true;
                        topo.HasBigCores = true;
                        return;

                    case 0xd08: // Cortex-A72
                    case 0xd09: // Cortex-A73
                    case 0xd0a: // Cortex-A75
                    case 0xd0b: // Cortex-A76
                    case 0xd0d: // Cortex-A77
                    case 0xd41: // Cortex-A78
                    case 0xd47: // Cortex-A710
                    case 0xd4d: // Cortex-A715
                    case 0xd81: // Cortex-A720
                    case 0xd87: // Cortex-A725
                        topo.HasBigCores = true;
                        return;

                    case 0xd03: // Cortex-A53
                    case 0xd05: // Cortex-A55
                    case 0xd46: // Cortex-A510
                    case 0xd80: // Cortex-A520
                        topo.HasLittleCores = true;
                        return;
                }
            }

            // Qualcomm Kryo / Oryon (0x51)
            if (implementer == 0x51)
            {
                if (part >= 0x001 && part <= 0x008)
                {
                    topo.HasPrimeCores = true;
                    topo.HasBigCores = true;
                }
                else if (part == 0x800 || part == 0x802 || part == 0x804)
                {
                    topo.HasBigCores = true;
                }
                else if (part == 0x801 || part == 0x803 || part == 0x805)
                {
                    topo.HasLittleCores = true;
                }
            }

            // Samsung Mongoose (0x53)
            if (implementer == 0x53 && part >= 0x001 && part <= 0x004)
                topo.HasBigCores = true;
        }

        private static int ParseHexAfterColon(string line)
        {
            int colon = line.IndexOf(':');
            if (colon < 0 || colon + 1 >= line.Length)
                return 0;

            string val = line.Substring(colon + 1).Trim();
            if (val.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                val = val.Substring(2);

            return int.TryParse(val, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;
        }

        private static string CollectAndroidHardwareCorpus(FnaLogClues fna, string cpuInfoText)
        {
            var chunks = new List<string>(10);

            string adapterDesc = TryReadGraphicsAdapterDescription();
            if (!string.IsNullOrEmpty(adapterDesc))
                chunks.Add(adapterDesc);

            if (!string.IsNullOrEmpty(fna.GpuProfileLine))
                chunks.Add(fna.GpuProfileLine);
            if (!string.IsNullOrEmpty(fna.Renderer))
                chunks.Add(fna.Renderer);
            if (!string.IsNullOrEmpty(cpuInfoText))
                chunks.Add(cpuInfoText);

            TryAppendFile(chunks, "/sys/class/kgsl/kgsl-3d0/gpu_model", 256);
            TryAppendFile(chunks, "/sys/class/misc/mali0/device/gpuinfo", 256);
            TryAppendFile(chunks, "/sys/devices/soc0/soc_id", 128);
            TryAppendFile(chunks, "/sys/devices/soc0/machine", 128);
            TryAppendFile(chunks, "/sys/devices/soc0/family", 128);

            return chunks.Count > 0 ? string.Join(" | ", chunks) : string.Empty;
        }

        private static FnaLogClues TryReadAuthoritativeFnaLogClues()
        {
            FnaLogClues clues = default;
            try
            {
                string savePath = Main.SavePath;
                if (string.IsNullOrEmpty(savePath))
                    return clues;

                string[] candidates =
                {
                    Path.Combine(savePath, "tModLoader-Logs", "client.log"),
                    Path.Combine(savePath, "Logs", "client.log"),
                    Path.Combine(savePath, "Logs", "game-process.log"),
                    Path.Combine(savePath, "tModLoader-Logs", "game-process.log"),
                    Path.Combine(savePath, "client.log"),
                    Path.Combine(savePath, "game-process.log")
                };

                for (int c = 0; c < candidates.Length; c++)
                {
                    string logPath = candidates[c];
                    if (!File.Exists(logPath))
                        continue;

                    using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var sr = new StreamReader(fs);
                    string line;
                    int lines = 0;
                    while ((line = sr.ReadLine()) != null && lines++ < 450)
                    {
                        // Explicitly skip candidate probe noise ("Checking driver[1]=D3D11", "skipped (hint mismatch)")
                        if (line.Contains("Checking driver[", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("hint mismatch", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (line.Contains("FNA3D Driver:", StringComparison.OrdinalIgnoreCase))
                            clues.Driver = ExtractAfterToken(line, "FNA3D Driver:");
                        else if (line.Contains("Selected driver:", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(clues.Driver))
                            clues.Driver = ExtractAfterToken(line, "Selected driver:");
                        else if (line.Contains("OpenGL Renderer:", StringComparison.OrdinalIgnoreCase))
                            clues.Renderer = ExtractAfterToken(line, "OpenGL Renderer:");
                        else if (line.Contains("Vulkan Device:", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(clues.Renderer))
                            clues.Renderer = ExtractAfterToken(line, "Vulkan Device:");
                        else if (line.Contains("D3D11 Adapter:", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(clues.Renderer))
                            clues.Renderer = ExtractAfterToken(line, "D3D11 Adapter:");
                        else if (line.Contains("Metal Device:", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(clues.Renderer))
                            clues.Renderer = ExtractAfterToken(line, "Metal Device:");
                        else if (line.Contains("GPU Profile=", StringComparison.OrdinalIgnoreCase))
                        {
                            clues.GpuProfileLine = line.Trim();
                            int bIdx = line.IndexOf("Backend=", StringComparison.OrdinalIgnoreCase);
                            if (bIdx >= 0)
                            {
                                string tail = line.Substring(bIdx + 8);
                                int gpuIdx = tail.IndexOf(" GPU=", StringComparison.OrdinalIgnoreCase);
                                clues.Backend = (gpuIdx > 0 ? tail.Substring(0, gpuIdx) : tail).Trim();
                            }
                        }
                    }

                    // Keep checking fallback logs if the first file existed but lacked GPU/renderer lines
                    if (!string.IsNullOrEmpty(clues.Renderer) || !string.IsNullOrEmpty(clues.GpuProfileLine))
                        break;
                }
            }
            catch (Exception)
            {
                return clues;
            }

            return clues;
        }

        private static string TryReadGraphicsAdapterDescription()
        {
            try
            {
                string desc = Main.graphics?.GraphicsDevice?.Adapter?.Description
                    ?? GraphicsAdapter.DefaultAdapter?.Description;
                if (!string.IsNullOrEmpty(desc) && !desc.StartsWith(@"\\.\DISPLAY", StringComparison.OrdinalIgnoreCase))
                    return desc.Trim();
            }
            catch (Exception)
            {
                return string.Empty;
            }

            return string.Empty;
        }

        internal static long TryReadProcMemInfoTotalBytes()
        {
            try
            {
                if (!File.Exists("/proc/meminfo"))
                    return 0L;

                using var fs = new FileStream("/proc/meminfo", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs);
                for (int i = 0; i < 6; i++)
                {
                    string line = sr.ReadLine();
                    if (line == null)
                        break;

                    if (line.StartsWith("MemTotal:", StringComparison.OrdinalIgnoreCase))
                    {
                        string[] parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 2 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long kb))
                            return kb * 1024L;
                    }
                }
            }
            catch (Exception)
            {
                return 0L;
            }

            return 0L;
        }

        private static long TryReadDesktopPhysicalRamBytes()
        {
            long procMem = TryReadProcMemInfoTotalBytes();
            if (procMem > 0)
                return procMem;

            return TryReadGcMemoryBytes();
        }

        private static long TryReadGcMemoryBytes()
        {
            try
            {
                return GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            }
            catch (Exception)
            {
                return 0L;
            }
        }

        private static string ReadEnv(string name)
        {
            try
            {
                return (Environment.GetEnvironmentVariable(name) ?? string.Empty).Trim();
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private static void TryAppendFile(List<string> chunks, string path, int maxChars)
        {
            string s = ReadSmallFile(path, maxChars);
            if (!string.IsNullOrEmpty(s))
                chunks.Add(s);
        }

        private static string ReadSmallFile(string path, int maxChars)
        {
            try
            {
                if (!File.Exists(path))
                    return string.Empty;

                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs);
                char[] buf = new char[maxChars];
                int read = sr.Read(buf, 0, maxChars);
                return read > 0 ? new string(buf, 0, read).Trim() : string.Empty;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private static string ExtractAfterToken(string line, string token)
        {
            int idx = line.IndexOf(token, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
                return string.Empty;
            return line.Substring(idx + token.Length).Trim();
        }

        private static string ExtractShortGpuLabel(string adapterDesc, string fnaRenderer)
        {
            string raw = !string.IsNullOrEmpty(fnaRenderer) ? fnaRenderer : adapterDesc;
            if (string.IsNullOrEmpty(raw))
                return string.Empty;

            raw = raw.Trim();
            int paren = raw.IndexOf(" (");
            if (paren > 12 && !raw.Contains("(TM)", StringComparison.OrdinalIgnoreCase) && !raw.Contains("(R)", StringComparison.OrdinalIgnoreCase))
                raw = raw.Substring(0, paren).Trim();

            return raw.Length > 36 ? raw.Substring(0, 36).Trim() : raw;
        }

        private static string NormalizeGpuProbe(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return string.Empty;

            string s = raw
                .Replace("(TM)", " ", StringComparison.OrdinalIgnoreCase)
                .Replace("(R)", " ", StringComparison.OrdinalIgnoreCase)
                .Replace("(C)", " ", StringComparison.OrdinalIgnoreCase);

            while (s.Contains("  ", StringComparison.Ordinal))
                s = s.Replace("  ", " ", StringComparison.Ordinal);

            return s.Trim();
        }

        /// <summary>
        /// Digit-boundary-aware substring matcher:
        /// - If token ends with a digit (e.g. "Mali-G71", "RX 550", "GT 710"), the character immediately
        ///   following the match must NOT be a digit (so "Mali-G71" never matches "Mali-G710" or "Mali-G715",
        ///   and "RX 550" never matches "RX 5500").
        /// - If token starts with a digit or letter, checks all occurrences in text.
        /// </summary>
        internal static bool ContainsTokenBounded(string text, string token)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(token))
                return false;

            bool endsDigit = char.IsDigit(token[token.Length - 1]);
            bool startsAlphaNum = char.IsLetterOrDigit(token[0]);
            int searchFrom = 0;

            while (searchFrom <= text.Length - token.Length)
            {
                int idx = text.IndexOf(token, searchFrom, StringComparison.OrdinalIgnoreCase);
                if (idx < 0)
                    return false;

                bool leftOk = true;
                if (startsAlphaNum && idx > 0)
                {
                    char prev = text[idx - 1];
                    // Prevent "RX 550" matching inside "XYZRX 550" or "710" matching inside "2710"
                    if (char.IsLetterOrDigit(prev))
                        leftOk = false;
                }

                bool rightOk = true;
                int end = idx + token.Length;
                if (endsDigit && end < text.Length && char.IsDigit(text[end]))
                    rightOk = false;

                if (leftOk && rightOk)
                    return true;

                searchFrom = idx + 1;
            }

            return false;
        }

        private static bool ContainsAnyBounded(string text, string[] tokens)
        {
            if (string.IsNullOrEmpty(text))
                return false;

            for (int i = 0; i < tokens.Length; i++)
            {
                if (ContainsTokenBounded(text, tokens[i]))
                    return true;
            }

            return false;
        }

        private static string JoinNonEmpty(params string[] parts)
        {
            var list = new List<string>(parts.Length);
            for (int i = 0; i < parts.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(parts[i]))
                    list.Add(parts[i].Trim());
            }
            return list.Count > 0 ? string.Join(" | ", list) : string.Empty;
        }
    }
}
