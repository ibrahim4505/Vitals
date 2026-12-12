using System;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace TempPulse
{
    public enum UiThemeId
    {
        Obsidian = 0,
        CarbonRed = 1,
        NordFrost = 2,
        EmeraldLab = 3,
        AmberAvionic = 4,
        TitaniumLight = 5,
        CobaltSteel = 6,
        Sandstone = 7,
        StealthMono = 8,
        CrimsonInk = 9
    }

    public enum TrayIconStyle
    {
        Precision = 0,
        GlassPill = 1,
        TelemetryBar = 2,
        CornerBracket = 3,
        ArcGauge = 4,
        SplitTag = 5,
        CrispOutline = 6,
        MinimalText = 7,
        VerticalMeter = 8,
        SolidBadge = 9
    }

    public enum PanelUiStyle
    {
        VitalsStudio = 0,
        PrecisionGrid = 1,
        NativeFluent = 2,
        MinimalGhost = 3,
        RadialCockpit = 4,
        SparklineScope = 5,
        BentoCards = 6,
        ProTable = 7,
        StudioMeters = 8,
        SplitStudio = 9
    }

    /// <summary>
    /// Curated, high-contrast, non-AI-slop instrument color themes for Vitals.
    /// Every theme defines a 3-tier surface hierarchy, restrained single primary accent,
    /// crisp 1px borders, and legibility-tuned semantic colors for both dark and light polarity.
    /// </summary>
    public sealed class UiThemePalette
    {
        public UiThemeId Id { get; set; }
        public string Name { get; set; }
        public bool IsLight { get; set; }

        // Panel & Menu Surfaces
        public Color BgCanvas { get; set; }
        public Color BgHeader { get; set; }
        public Color BgTabBar { get; set; }
        public Color BgSubBar { get; set; }
        public Color BgHover { get; set; }
        public Color BorderOuter { get; set; }
        public Color Hairline { get; set; }
        public Color SegEmpty { get; set; }
        public Color ScrollTrack { get; set; }
        public Color ScrollThumb { get; set; }

        // Typography & Accents
        public Color TextPrimary { get; set; }
        public Color TextMuted { get; set; }
        public Color TextMicro { get; set; }
        public Color Accent { get; set; }
        public Color AccentText { get; set; }
        public Color MemNormal { get; set; }
        public Color FanText { get; set; }
        public Color Danger { get; set; }

        // Semantic Status (tuned per dark/light polarity)
        public Color StatusCool { get; set; }
        public Color StatusWarm { get; set; }
        public Color StatusHot { get; set; }
        public Color StatusCritical { get; set; }

        // In-Game HUD Overlay Surface
        public Color HudBgGlass { get; set; }
        public Color HudBgGraph { get; set; }
        public Color HudBorder { get; set; }
        public Color HudDivider { get; set; }
        public Color HudLabel { get; set; }
        public Color HudValue { get; set; }
        public Color HudShadow { get; set; }

        // Taskbar Widget Surface
        public Color TaskbarBg { get; set; }
        public Color TaskbarBorder { get; set; }
        public Color TaskbarDivider { get; set; }
        public Color TaskbarLabel { get; set; }

        // Tray Tile Surface
        public Color TrayBg { get; set; }
        public Color TrayBorder { get; set; }
        public Color TrayText { get; set; }

        public Color GetTempColor(float tempC, int warnThresholdC)
        {
            if (float.IsNaN(tempC) || tempC < 0f) return TextMicro;
            if (tempC >= warnThresholdC) return StatusCritical;
            if (tempC >= warnThresholdC - 13) return StatusHot;
            if (tempC >= 55f) return StatusWarm;
            return StatusCool;
        }
    }

    public static class VitalsThemes
    {
        public static readonly UiThemePalette[] All = CreateThemes();

        public static readonly string[] TrayStyleNames =
        {
            "PRECISION",
            "KAPSÜL",
            "ALT BAR",
            "KÖŞE HUD",
            "KADRAN",
            "ETİKETLİ",
            "ÇERÇEVE",
            "SAF SAYI",
            "DİKEY BAR",
            "DOLU KUTU"
        };

        public static readonly string[] PanelUiNames =
        {
            "VITALS STUDIO",
            "PRECISION (B)",
            "FLUENT (A)",
            "MİNİMAL (C)",
            "KADRAN (DIAL)",
            "GRAFİK (SCOPE)",
            "BENTO KART",
            "PRO TABLO",
            "VU METRE",
            "İKİLİ SÜTUN"
        };

        public static readonly string[] PanelUiDescriptions =
        {
            "2×2 modern kartlar · Fan",
            "Mat ızgara · Segment bar",
            "Win11 akıcı satırlar",
            "Sıfır kart · Ultra sade",
            "4 dairesel kadran",
            "Canlı ısı grafikleri",
            "Modüler bento kartlar",
            "Yoğun sensör tablosu",
            "Yatay seviye barları",
            "Asimetrik 2 sütun"
        };

        public static UiThemePalette Get(UiThemeId id)
        {
            int idx = (int)id;
            if (idx < 0 || idx >= All.Length) idx = 0;
            return All[idx];
        }

        public static string GetTrayStyleName(TrayIconStyle style)
        {
            int idx = (int)style;
            if (idx < 0 || idx >= TrayStyleNames.Length) idx = 0;
            return TrayStyleNames[idx];
        }

        public static string GetPanelUiName(PanelUiStyle style)
        {
            int idx = (int)style;
            if (idx < 0 || idx >= PanelUiNames.Length) idx = 0;
            return PanelUiNames[idx];
        }

        public static string GetPanelUiDescription(PanelUiStyle style)
        {
            int idx = (int)style;
            if (idx < 0 || idx >= PanelUiDescriptions.Length) idx = 0;
            return PanelUiDescriptions[idx];
        }

        private static UiThemePalette[] CreateThemes()
        {
            return new UiThemePalette[]
            {
                // 0. OBSIDIAN (Vitals Studio Default — Deep Carbon Slate + Hardware Signal Orange)
                new UiThemePalette
                {
                    Id = UiThemeId.Obsidian,
                    Name = "OBSIDIAN",
                    IsLight = false,
                    BgCanvas = Color.FromArgb(14, 17, 23),
                    BgHeader = Color.FromArgb(19, 23, 32),
                    BgTabBar = Color.FromArgb(11, 14, 20),
                    BgSubBar = Color.FromArgb(15, 19, 27),
                    BgHover = Color.FromArgb(28, 34, 47),
                    BorderOuter = Color.FromArgb(38, 46, 62),
                    Hairline = Color.FromArgb(30, 36, 49),
                    SegEmpty = Color.FromArgb(31, 38, 52),
                    ScrollTrack = Color.FromArgb(18, 22, 30),
                    ScrollThumb = Color.FromArgb(72, 84, 106),
                    TextPrimary = Color.FromArgb(242, 244, 248),
                    TextMuted = Color.FromArgb(152, 162, 180),
                    TextMicro = Color.FromArgb(118, 129, 148),
                    Accent = Color.FromArgb(255, 107, 26),
                    AccentText = Color.FromArgb(255, 255, 255),
                    MemNormal = Color.FromArgb(214, 220, 232),
                    FanText = Color.FromArgb(56, 189, 248),
                    Danger = Color.FromArgb(248, 86, 86),
                    StatusCool = Color.FromArgb(16, 216, 118),
                    StatusWarm = Color.FromArgb(245, 194, 34),
                    StatusHot = Color.FromArgb(255, 138, 36),
                    StatusCritical = Color.FromArgb(255, 68, 68),
                    HudBgGlass = Color.FromArgb(182, 8, 10, 16),
                    HudBgGraph = Color.FromArgb(195, 14, 18, 28),
                    HudBorder = Color.FromArgb(165, 76, 94, 124),
                    HudDivider = Color.FromArgb(165, 86, 104, 136),
                    HudLabel = Color.FromArgb(255, 240, 245, 255),
                    HudValue = Color.FromArgb(255, 255, 255, 255),
                    HudShadow = Color.FromArgb(240, 0, 0, 0),
                    TaskbarBg = Color.FromArgb(228, 14, 17, 23),
                    TaskbarBorder = Color.FromArgb(210, 44, 54, 72),
                    TaskbarDivider = Color.FromArgb(140, 56, 68, 88),
                    TaskbarLabel = Color.FromArgb(255, 164, 174, 192),
                    TrayBg = Color.FromArgb(255, 14, 17, 23),
                    TrayBorder = Color.FromArgb(255, 58, 68, 86),
                    TrayText = Color.FromArgb(255, 242, 244, 248)
                },

                // 1. CARBON RED (Motorsport Telemetry — Deep Carbon + Racing Red)
                new UiThemePalette
                {
                    Id = UiThemeId.CarbonRed,
                    Name = "CARBON RED",
                    IsLight = false,
                    BgCanvas = Color.FromArgb(14, 12, 13),
                    BgHeader = Color.FromArgb(22, 18, 20),
                    BgTabBar = Color.FromArgb(17, 14, 16),
                    BgSubBar = Color.FromArgb(18, 15, 17),
                    BgHover = Color.FromArgb(36, 28, 31),
                    BorderOuter = Color.FromArgb(62, 46, 50),
                    Hairline = Color.FromArgb(44, 34, 37),
                    SegEmpty = Color.FromArgb(40, 32, 35),
                    ScrollTrack = Color.FromArgb(26, 20, 22),
                    ScrollThumb = Color.FromArgb(120, 82, 88),
                    TextPrimary = Color.FromArgb(245, 242, 243),
                    TextMuted = Color.FromArgb(178, 166, 170),
                    TextMicro = Color.FromArgb(136, 122, 126),
                    Accent = Color.FromArgb(230, 57, 70),
                    AccentText = Color.FromArgb(255, 255, 255),
                    MemNormal = Color.FromArgb(224, 214, 218),
                    FanText = Color.FromArgb(156, 218, 240),
                    Danger = Color.FromArgb(255, 72, 88),
                    StatusCool = Color.FromArgb(16, 240, 140),
                    StatusWarm = Color.FromArgb(255, 212, 59),
                    StatusHot = Color.FromArgb(255, 128, 42),
                    StatusCritical = Color.FromArgb(255, 59, 69),
                    HudBgGlass = Color.FromArgb(186, 14, 10, 12),
                    HudBgGraph = Color.FromArgb(200, 22, 16, 18),
                    HudBorder = Color.FromArgb(175, 130, 56, 66),
                    HudDivider = Color.FromArgb(165, 118, 64, 72),
                    HudLabel = Color.FromArgb(255, 246, 238, 240),
                    HudValue = Color.FromArgb(255, 255, 255, 255),
                    HudShadow = Color.FromArgb(240, 0, 0, 0),
                    TaskbarBg = Color.FromArgb(230, 16, 12, 14),
                    TaskbarBorder = Color.FromArgb(215, 78, 46, 52),
                    TaskbarDivider = Color.FromArgb(150, 84, 52, 58),
                    TaskbarLabel = Color.FromArgb(255, 188, 172, 176),
                    TrayBg = Color.FromArgb(255, 16, 12, 14),
                    TrayBorder = Color.FromArgb(255, 84, 54, 60),
                    TrayText = Color.FromArgb(255, 246, 242, 244)
                },

                // 2. NORD FROST (Scandinavian Arctic Slate + Ice Cyan)
                new UiThemePalette
                {
                    Id = UiThemeId.NordFrost,
                    Name = "NORD FROST",
                    IsLight = false,
                    BgCanvas = Color.FromArgb(24, 28, 36),
                    BgHeader = Color.FromArgb(32, 38, 49),
                    BgTabBar = Color.FromArgb(27, 32, 42),
                    BgSubBar = Color.FromArgb(29, 34, 45),
                    BgHover = Color.FromArgb(46, 54, 69),
                    BorderOuter = Color.FromArgb(67, 78, 98),
                    Hairline = Color.FromArgb(49, 58, 74),
                    SegEmpty = Color.FromArgb(46, 54, 68),
                    ScrollTrack = Color.FromArgb(32, 38, 48),
                    ScrollThumb = Color.FromArgb(106, 124, 152),
                    TextPrimary = Color.FromArgb(236, 239, 244),
                    TextMuted = Color.FromArgb(176, 188, 206),
                    TextMicro = Color.FromArgb(132, 146, 168),
                    Accent = Color.FromArgb(136, 192, 208),
                    AccentText = Color.FromArgb(22, 26, 34),
                    MemNormal = Color.FromArgb(208, 220, 232),
                    FanText = Color.FromArgb(143, 188, 187),
                    Danger = Color.FromArgb(219, 98, 108),
                    StatusCool = Color.FromArgb(136, 224, 168),
                    StatusWarm = Color.FromArgb(235, 203, 139),
                    StatusHot = Color.FromArgb(208, 135, 112),
                    StatusCritical = Color.FromArgb(225, 92, 104),
                    HudBgGlass = Color.FromArgb(186, 22, 27, 36),
                    HudBgGraph = Color.FromArgb(200, 30, 37, 48),
                    HudBorder = Color.FromArgb(180, 100, 132, 156),
                    HudDivider = Color.FromArgb(165, 86, 110, 132),
                    HudLabel = Color.FromArgb(255, 228, 236, 246),
                    HudValue = Color.FromArgb(255, 244, 248, 255),
                    HudShadow = Color.FromArgb(235, 10, 14, 20),
                    TaskbarBg = Color.FromArgb(232, 24, 29, 38),
                    TaskbarBorder = Color.FromArgb(215, 74, 92, 116),
                    TaskbarDivider = Color.FromArgb(150, 74, 92, 116),
                    TaskbarLabel = Color.FromArgb(255, 178, 194, 214),
                    TrayBg = Color.FromArgb(255, 26, 31, 40),
                    TrayBorder = Color.FromArgb(255, 84, 102, 126),
                    TrayText = Color.FromArgb(255, 236, 240, 246)
                },

                // 3. EMERALD LAB (Oscilloscope Graphite + Phosphor Emerald)
                new UiThemePalette
                {
                    Id = UiThemeId.EmeraldLab,
                    Name = "EMERALD LAB",
                    IsLight = false,
                    BgCanvas = Color.FromArgb(11, 16, 13),
                    BgHeader = Color.FromArgb(17, 25, 20),
                    BgTabBar = Color.FromArgb(13, 19, 16),
                    BgSubBar = Color.FromArgb(14, 21, 17),
                    BgHover = Color.FromArgb(25, 39, 31),
                    BorderOuter = Color.FromArgb(42, 68, 54),
                    Hairline = Color.FromArgb(30, 48, 38),
                    SegEmpty = Color.FromArgb(28, 44, 35),
                    ScrollTrack = Color.FromArgb(18, 28, 22),
                    ScrollThumb = Color.FromArgb(68, 118, 92),
                    TextPrimary = Color.FromArgb(234, 246, 239),
                    TextMuted = Color.FromArgb(154, 184, 168),
                    TextMicro = Color.FromArgb(110, 142, 125),
                    Accent = Color.FromArgb(16, 185, 129),
                    AccentText = Color.FromArgb(10, 16, 13),
                    MemNormal = Color.FromArgb(196, 226, 210),
                    FanText = Color.FromArgb(110, 231, 210),
                    Danger = Color.FromArgb(248, 96, 96),
                    StatusCool = Color.FromArgb(16, 238, 148),
                    StatusWarm = Color.FromArgb(245, 218, 58),
                    StatusHot = Color.FromArgb(251, 146, 60),
                    StatusCritical = Color.FromArgb(255, 72, 72),
                    HudBgGlass = Color.FromArgb(186, 9, 16, 12),
                    HudBgGraph = Color.FromArgb(200, 14, 24, 18),
                    HudBorder = Color.FromArgb(175, 42, 124, 90),
                    HudDivider = Color.FromArgb(165, 48, 104, 78),
                    HudLabel = Color.FromArgb(255, 226, 246, 235),
                    HudValue = Color.FromArgb(255, 248, 255, 250),
                    HudShadow = Color.FromArgb(240, 0, 0, 0),
                    TaskbarBg = Color.FromArgb(230, 11, 17, 14),
                    TaskbarBorder = Color.FromArgb(215, 44, 86, 64),
                    TaskbarDivider = Color.FromArgb(150, 46, 84, 64),
                    TaskbarLabel = Color.FromArgb(255, 160, 194, 176),
                    TrayBg = Color.FromArgb(255, 12, 18, 15),
                    TrayBorder = Color.FromArgb(255, 52, 92, 70),
                    TrayText = Color.FromArgb(255, 236, 248, 240)
                },

                // 4. AMBER AVIONIC (Warm Cockpit Charcoal + Instrument Amber)
                new UiThemePalette
                {
                    Id = UiThemeId.AmberAvionic,
                    Name = "AMBER CRT",
                    IsLight = false,
                    BgCanvas = Color.FromArgb(18, 15, 12),
                    BgHeader = Color.FromArgb(27, 23, 18),
                    BgTabBar = Color.FromArgb(21, 18, 14),
                    BgSubBar = Color.FromArgb(23, 19, 15),
                    BgHover = Color.FromArgb(42, 35, 27),
                    BorderOuter = Color.FromArgb(72, 58, 42),
                    Hairline = Color.FromArgb(50, 41, 31),
                    SegEmpty = Color.FromArgb(44, 37, 28),
                    ScrollTrack = Color.FromArgb(28, 23, 18),
                    ScrollThumb = Color.FromArgb(132, 104, 68),
                    TextPrimary = Color.FromArgb(248, 241, 228),
                    TextMuted = Color.FromArgb(186, 170, 146),
                    TextMicro = Color.FromArgb(142, 126, 102),
                    Accent = Color.FromArgb(245, 158, 11),
                    AccentText = Color.FromArgb(18, 15, 12),
                    MemNormal = Color.FromArgb(234, 216, 184),
                    FanText = Color.FromArgb(164, 214, 226),
                    Danger = Color.FromArgb(248, 86, 72),
                    StatusCool = Color.FromArgb(110, 231, 134),
                    StatusWarm = Color.FromArgb(252, 211, 77),
                    StatusHot = Color.FromArgb(249, 115, 22),
                    StatusCritical = Color.FromArgb(248, 68, 68),
                    HudBgGlass = Color.FromArgb(186, 16, 13, 9),
                    HudBgGraph = Color.FromArgb(200, 26, 21, 15),
                    HudBorder = Color.FromArgb(175, 142, 104, 48),
                    HudDivider = Color.FromArgb(165, 122, 94, 52),
                    HudLabel = Color.FromArgb(255, 248, 238, 218),
                    HudValue = Color.FromArgb(255, 255, 250, 238),
                    HudShadow = Color.FromArgb(240, 0, 0, 0),
                    TaskbarBg = Color.FromArgb(230, 18, 15, 11),
                    TaskbarBorder = Color.FromArgb(215, 86, 68, 44),
                    TaskbarDivider = Color.FromArgb(150, 88, 70, 48),
                    TaskbarLabel = Color.FromArgb(255, 198, 180, 152),
                    TrayBg = Color.FromArgb(255, 18, 15, 12),
                    TrayBorder = Color.FromArgb(255, 92, 74, 50),
                    TrayText = Color.FromArgb(255, 250, 242, 226)
                },

                // 5. TITANIUM LIGHT (Crisp Daylight Architectural Light + Precision Cobalt)
                new UiThemePalette
                {
                    Id = UiThemeId.TitaniumLight,
                    Name = "TITANIUM LIGHT",
                    IsLight = true,
                    BgCanvas = Color.FromArgb(244, 245, 248),
                    BgHeader = Color.FromArgb(255, 255, 255),
                    BgTabBar = Color.FromArgb(235, 238, 243),
                    BgSubBar = Color.FromArgb(238, 240, 245),
                    BgHover = Color.FromArgb(224, 229, 238),
                    BorderOuter = Color.FromArgb(196, 203, 214),
                    Hairline = Color.FromArgb(216, 221, 230),
                    SegEmpty = Color.FromArgb(214, 220, 230),
                    ScrollTrack = Color.FromArgb(232, 236, 242),
                    ScrollThumb = Color.FromArgb(152, 162, 178),
                    TextPrimary = Color.FromArgb(17, 24, 39),
                    TextMuted = Color.FromArgb(75, 85, 99),
                    TextMicro = Color.FromArgb(107, 114, 128),
                    Accent = Color.FromArgb(37, 99, 235),
                    AccentText = Color.FromArgb(255, 255, 255),
                    MemNormal = Color.FromArgb(51, 65, 85),
                    FanText = Color.FromArgb(3, 105, 161),
                    Danger = Color.FromArgb(220, 38, 38),
                    StatusCool = Color.FromArgb(5, 150, 105),
                    StatusWarm = Color.FromArgb(180, 118, 8),
                    StatusHot = Color.FromArgb(217, 88, 12),
                    StatusCritical = Color.FromArgb(220, 38, 38),
                    // HUD stays sleek dark-tinted for crisp readability over bright games, with cobalt border
                    HudBgGlass = Color.FromArgb(186, 15, 20, 30),
                    HudBgGraph = Color.FromArgb(200, 22, 29, 44),
                    HudBorder = Color.FromArgb(185, 74, 124, 218),
                    HudDivider = Color.FromArgb(165, 90, 122, 178),
                    HudLabel = Color.FromArgb(255, 238, 244, 255),
                    HudValue = Color.FromArgb(255, 255, 255, 255),
                    HudShadow = Color.FromArgb(240, 0, 0, 0),
                    TaskbarBg = Color.FromArgb(236, 246, 248, 252),
                    TaskbarBorder = Color.FromArgb(220, 182, 192, 208),
                    TaskbarDivider = Color.FromArgb(180, 196, 204, 218),
                    TaskbarLabel = Color.FromArgb(255, 72, 82, 98),
                    TrayBg = Color.FromArgb(255, 244, 246, 250),
                    TrayBorder = Color.FromArgb(255, 156, 166, 184),
                    TrayText = Color.FromArgb(255, 17, 24, 39)
                },

                // 6. COBALT STEEL (Aviation HUD — Deep Navy Graphite + Precision Cobalt)
                new UiThemePalette
                {
                    Id = UiThemeId.CobaltSteel,
                    Name = "COBALT STEEL",
                    IsLight = false,
                    BgCanvas = Color.FromArgb(13, 17, 23),
                    BgHeader = Color.FromArgb(22, 27, 34),
                    BgTabBar = Color.FromArgb(16, 21, 28),
                    BgSubBar = Color.FromArgb(17, 22, 30),
                    BgHover = Color.FromArgb(33, 41, 52),
                    BorderOuter = Color.FromArgb(48, 59, 76),
                    Hairline = Color.FromArgb(35, 43, 56),
                    SegEmpty = Color.FromArgb(33, 41, 53),
                    ScrollTrack = Color.FromArgb(21, 26, 34),
                    ScrollThumb = Color.FromArgb(84, 102, 128),
                    TextPrimary = Color.FromArgb(235, 242, 252),
                    TextMuted = Color.FromArgb(154, 168, 188),
                    TextMicro = Color.FromArgb(118, 132, 152),
                    Accent = Color.FromArgb(59, 130, 246),
                    AccentText = Color.FromArgb(255, 255, 255),
                    MemNormal = Color.FromArgb(196, 214, 238),
                    FanText = Color.FromArgb(125, 211, 252),
                    Danger = Color.FromArgb(248, 81, 73),
                    StatusCool = Color.FromArgb(46, 234, 146),
                    StatusWarm = Color.FromArgb(245, 208, 48),
                    StatusHot = Color.FromArgb(251, 146, 60),
                    StatusCritical = Color.FromArgb(248, 81, 73),
                    HudBgGlass = Color.FromArgb(184, 10, 15, 24),
                    HudBgGraph = Color.FromArgb(198, 16, 23, 36),
                    HudBorder = Color.FromArgb(180, 62, 112, 186),
                    HudDivider = Color.FromArgb(165, 68, 102, 152),
                    HudLabel = Color.FromArgb(255, 232, 242, 255),
                    HudValue = Color.FromArgb(255, 255, 255, 255),
                    HudShadow = Color.FromArgb(240, 0, 0, 0),
                    TaskbarBg = Color.FromArgb(230, 13, 18, 26),
                    TaskbarBorder = Color.FromArgb(215, 52, 74, 106),
                    TaskbarDivider = Color.FromArgb(150, 56, 78, 110),
                    TaskbarLabel = Color.FromArgb(255, 162, 180, 204),
                    TrayBg = Color.FromArgb(255, 13, 17, 24),
                    TrayBorder = Color.FromArgb(255, 62, 82, 112),
                    TrayText = Color.FromArgb(255, 236, 242, 252)
                },

                // 7. SANDSTONE (Warm Architectural Stone + Terracotta Copper)
                new UiThemePalette
                {
                    Id = UiThemeId.Sandstone,
                    Name = "SANDSTONE",
                    IsLight = false,
                    BgCanvas = Color.FromArgb(23, 21, 19),
                    BgHeader = Color.FromArgb(33, 30, 27),
                    BgTabBar = Color.FromArgb(27, 25, 22),
                    BgSubBar = Color.FromArgb(28, 26, 23),
                    BgHover = Color.FromArgb(47, 43, 39),
                    BorderOuter = Color.FromArgb(74, 68, 62),
                    Hairline = Color.FromArgb(52, 48, 43),
                    SegEmpty = Color.FromArgb(48, 44, 39),
                    ScrollTrack = Color.FromArgb(32, 29, 26),
                    ScrollThumb = Color.FromArgb(124, 112, 100),
                    TextPrimary = Color.FromArgb(242, 239, 233),
                    TextMuted = Color.FromArgb(182, 174, 164),
                    TextMicro = Color.FromArgb(142, 134, 124),
                    Accent = Color.FromArgb(217, 119, 87),
                    AccentText = Color.FromArgb(22, 19, 17),
                    MemNormal = Color.FromArgb(222, 214, 204),
                    FanText = Color.FromArgb(156, 206, 214),
                    Danger = Color.FromArgb(238, 92, 82),
                    StatusCool = Color.FromArgb(118, 216, 152),
                    StatusWarm = Color.FromArgb(240, 202, 92),
                    StatusHot = Color.FromArgb(232, 132, 68),
                    StatusCritical = Color.FromArgb(238, 86, 78),
                    HudBgGlass = Color.FromArgb(186, 20, 18, 16),
                    HudBgGraph = Color.FromArgb(200, 30, 27, 24),
                    HudBorder = Color.FromArgb(175, 136, 102, 86),
                    HudDivider = Color.FromArgb(165, 112, 98, 88),
                    HudLabel = Color.FromArgb(255, 244, 238, 230),
                    HudValue = Color.FromArgb(255, 252, 248, 244),
                    HudShadow = Color.FromArgb(240, 0, 0, 0),
                    TaskbarBg = Color.FromArgb(230, 23, 21, 19),
                    TaskbarBorder = Color.FromArgb(215, 84, 74, 66),
                    TaskbarDivider = Color.FromArgb(150, 88, 78, 70),
                    TaskbarLabel = Color.FromArgb(255, 192, 182, 172),
                    TrayBg = Color.FromArgb(255, 23, 21, 19),
                    TrayBorder = Color.FromArgb(255, 92, 82, 74),
                    TrayText = Color.FromArgb(255, 244, 240, 234)
                },

                // 8. STEALTH MONO (True Pitch Black + Razor Pure White Monochrome)
                new UiThemePalette
                {
                    Id = UiThemeId.StealthMono,
                    Name = "STEALTH MONO",
                    IsLight = false,
                    BgCanvas = Color.FromArgb(8, 8, 10),
                    BgHeader = Color.FromArgb(15, 15, 18),
                    BgTabBar = Color.FromArgb(11, 11, 14),
                    BgSubBar = Color.FromArgb(12, 12, 15),
                    BgHover = Color.FromArgb(28, 28, 32),
                    BorderOuter = Color.FromArgb(56, 56, 62),
                    Hairline = Color.FromArgb(34, 34, 38),
                    SegEmpty = Color.FromArgb(30, 30, 35),
                    ScrollTrack = Color.FromArgb(16, 16, 19),
                    ScrollThumb = Color.FromArgb(104, 104, 112),
                    TextPrimary = Color.FromArgb(248, 248, 250),
                    TextMuted = Color.FromArgb(168, 168, 176),
                    TextMicro = Color.FromArgb(122, 122, 130),
                    Accent = Color.FromArgb(242, 242, 246),
                    AccentText = Color.FromArgb(8, 8, 10),
                    MemNormal = Color.FromArgb(216, 216, 222),
                    FanText = Color.FromArgb(196, 196, 206),
                    Danger = Color.FromArgb(255, 76, 76),
                    StatusCool = Color.FromArgb(148, 242, 182),
                    StatusWarm = Color.FromArgb(244, 220, 118),
                    StatusHot = Color.FromArgb(248, 158, 76),
                    StatusCritical = Color.FromArgb(255, 74, 74),
                    HudBgGlass = Color.FromArgb(192, 5, 5, 7),
                    HudBgGraph = Color.FromArgb(206, 12, 12, 15),
                    HudBorder = Color.FromArgb(175, 118, 118, 128),
                    HudDivider = Color.FromArgb(160, 96, 96, 106),
                    HudLabel = Color.FromArgb(255, 242, 242, 246),
                    HudValue = Color.FromArgb(255, 255, 255, 255),
                    HudShadow = Color.FromArgb(245, 0, 0, 0),
                    TaskbarBg = Color.FromArgb(234, 8, 8, 10),
                    TaskbarBorder = Color.FromArgb(215, 68, 68, 74),
                    TaskbarDivider = Color.FromArgb(150, 70, 70, 78),
                    TaskbarLabel = Color.FromArgb(255, 176, 176, 184),
                    TrayBg = Color.FromArgb(255, 8, 8, 10),
                    TrayBorder = Color.FromArgb(255, 82, 82, 90),
                    TrayText = Color.FromArgb(255, 248, 248, 252)
                },

                // 9. CRIMSON INK (Tokyo Drafting Instrument — Deep Sumi Ink + Crisp Rose-Crimson)
                new UiThemePalette
                {
                    Id = UiThemeId.CrimsonInk,
                    Name = "CRIMSON INK",
                    IsLight = false,
                    BgCanvas = Color.FromArgb(17, 14, 18),
                    BgHeader = Color.FromArgb(26, 21, 28),
                    BgTabBar = Color.FromArgb(20, 16, 22),
                    BgSubBar = Color.FromArgb(21, 17, 23),
                    BgHover = Color.FromArgb(40, 32, 43),
                    BorderOuter = Color.FromArgb(68, 52, 72),
                    Hairline = Color.FromArgb(46, 36, 50),
                    SegEmpty = Color.FromArgb(42, 33, 46),
                    ScrollTrack = Color.FromArgb(25, 20, 27),
                    ScrollThumb = Color.FromArgb(124, 90, 112),
                    TextPrimary = Color.FromArgb(246, 241, 246),
                    TextMuted = Color.FromArgb(182, 168, 184),
                    TextMicro = Color.FromArgb(138, 124, 142),
                    Accent = Color.FromArgb(244, 63, 94),
                    AccentText = Color.FromArgb(255, 255, 255),
                    MemNormal = Color.FromArgb(224, 210, 226),
                    FanText = Color.FromArgb(152, 218, 244),
                    Danger = Color.FromArgb(255, 76, 98),
                    StatusCool = Color.FromArgb(52, 238, 158),
                    StatusWarm = Color.FromArgb(250, 214, 72),
                    StatusHot = Color.FromArgb(251, 138, 60),
                    StatusCritical = Color.FromArgb(255, 68, 92),
                    HudBgGlass = Color.FromArgb(186, 15, 11, 17),
                    HudBgGraph = Color.FromArgb(200, 24, 18, 27),
                    HudBorder = Color.FromArgb(180, 144, 64, 92),
                    HudDivider = Color.FromArgb(165, 118, 68, 94),
                    HudLabel = Color.FromArgb(255, 246, 238, 246),
                    HudValue = Color.FromArgb(255, 255, 255, 255),
                    HudShadow = Color.FromArgb(240, 0, 0, 0),
                    TaskbarBg = Color.FromArgb(230, 17, 13, 19),
                    TaskbarBorder = Color.FromArgb(215, 86, 52, 74),
                    TaskbarDivider = Color.FromArgb(150, 88, 56, 78),
                    TaskbarLabel = Color.FromArgb(255, 192, 174, 192),
                    TrayBg = Color.FromArgb(255, 17, 14, 19),
                    TrayBorder = Color.FromArgb(255, 92, 60, 82),
                    TrayText = Color.FromArgb(255, 246, 241, 246)
                }
            };
        }
    }

    /// <summary>
    /// Precision vector-drawn geometric "V" brand mark for Vitals.
    /// Crisp chamfered architectural V with a subtle telemetry pulse cut — zero bitmap blur.
    /// </summary>
    public static class VitalsBranding
    {
        public static void DrawVLogo(Graphics g, RectangleF bounds, Color accentColor, Color secondaryColor, bool drawFrame)
        {
            SmoothingMode prevSm = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            float x = bounds.X;
            float y = bounds.Y;
            float s = Math.Min(bounds.Width, bounds.Height);

            if (drawFrame)
            {
                using (SolidBrush bg = new SolidBrush(Color.FromArgb(255, 16, 16, 20)))
                    g.FillRectangle(bg, x, y, s, s);
                using (Pen bp = new Pen(Color.FromArgb(255, 58, 58, 70), Math.Max(1f, s * 0.05f)))
                    g.DrawRectangle(bp, x + 0.5f, y + 0.5f, s - 1f, s - 1f);
            }

            // Left structural leg (crisp primary stroke)
            PointF[] leftLeg =
            {
                new PointF(x + s * 0.14f, y + s * 0.16f),
                new PointF(x + s * 0.35f, y + s * 0.16f),
                new PointF(x + s * 0.51f, y + s * 0.65f),
                new PointF(x + s * 0.44f, y + s * 0.84f)
            };

            // Right rising precision leg (accent stroke with clean diagonal cut)
            PointF[] rightLeg =
            {
                new PointF(x + s * 0.475f, y + s * 0.85f),
                new PointF(x + s * 0.575f, y + s * 0.85f),
                new PointF(x + s * 0.86f, y + s * 0.16f),
                new PointF(x + s * 0.665f, y + s * 0.16f)
            };

            using (SolidBrush bLeft = new SolidBrush(secondaryColor))
                g.FillPolygon(bLeft, leftLeg);
            using (SolidBrush bRight = new SolidBrush(accentColor))
                g.FillPolygon(bRight, rightLeg);

            g.SmoothingMode = prevSm;
        }
    }
}
