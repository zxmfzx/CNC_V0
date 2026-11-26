using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace Cnc.Core
{
    public sealed class UiThemeColorsSpec
    {
        [JsonProperty("panelBgHex")] public string PanelBgHex { get; init; } = "#141921";
        [JsonProperty("panelTextureOpacity")] public float PanelTextureOpacity { get; init; } = 1.00f;
        [JsonProperty("panelBgAlpha")] public float PanelBgAlpha { get; init; } = 0.88f;
        [JsonProperty("instrumentBgHex")] public string InstrumentBgHex { get; init; } = "#080A0F";
        [JsonProperty("instrumentBgAlpha")] public float InstrumentBgAlpha { get; init; } = 0.94f;
        [JsonProperty("cardBgHex")] public string CardBgHex { get; init; } = "#212938";
        [JsonProperty("cardBgAlpha")] public float CardBgAlpha { get; init; } = 0.90f;
        [JsonProperty("cardDisabledBgHex")] public string CardDisabledBgHex { get; init; } = "#19191E";
        [JsonProperty("cardDisabledBgAlpha")] public float CardDisabledBgAlpha { get; init; } = 0.72f;
        [JsonProperty("borderHex")] public string BorderHex { get; init; } = "#47576B";
        [JsonProperty("accentHex")] public string AccentHex { get; init; } = "#388FF5";
        [JsonProperty("buttonHighlightHex")] public string ButtonHighlightHex { get; init; } = "#3B5980";
        [JsonProperty("buttonHighlightBorderHex")] public string ButtonHighlightBorderHex { get; init; } = "#FFDB4D";
        [JsonProperty("selectionCardBorderHex")] public string SelectionCardBorderHex { get; init; } = "#FFDB4D";
        [JsonProperty("stanceActiveBgHex")] public string StanceActiveBgHex { get; init; } = "#388FF5";
        [JsonProperty("stanceActiveBorderHex")] public string StanceActiveBorderHex { get; init; } = "#FFFFFF";
        [JsonProperty("fundsTextHex")] public string FundsTextHex { get; init; } = "#FFDB4D";
        [JsonProperty("textHex")] public string TextHex { get; init; } = "#EBF2FF";
        [JsonProperty("mutedTextHex")] public string MutedTextHex { get; init; } = "#9AA8B8";
        [JsonProperty("textShadowHex")] public string TextShadowHex { get; init; } = "#000000";
        [JsonProperty("textShadowAlpha")] public float TextShadowAlpha { get; init; } = 0.82f;
        [JsonProperty("powerSupplyHex")] public string PowerSupplyHex { get; init; } = "#2EC747";
        [JsonProperty("powerWarningHex")] public string PowerWarningHex { get; init; } = "#F2C230";
        [JsonProperty("powerDemandHex")] public string PowerDemandHex { get; init; } = "#E0332E";
        [JsonProperty("powerSliderHex")] public string PowerSliderHex { get; init; } = "#FFFFFF";
        [JsonProperty("hpHighHex")] public string HpHighHex { get; init; } = "#30D654";
        [JsonProperty("hpMidHex")] public string HpMidHex { get; init; } = "#F5C82E";
        [JsonProperty("hpLowHex")] public string HpLowHex { get; init; } = "#EB362E";
        [JsonProperty("hotkeyTextHex")] public string HotkeyTextHex { get; init; } = "#FFDB4D";
        [JsonProperty("radarFrustumHex")] public string RadarFrustumHex { get; init; } = "#F5C346";
        [JsonProperty("radarFrustumFillAlpha")] public float RadarFrustumFillAlpha { get; init; } = 0.18f;
        [JsonProperty("radarOreHex")] public string RadarOreHex { get; init; } = "#FFD447";
        [JsonProperty("radarEnemyHex")] public string RadarEnemyHex { get; init; } = "#F5413C";
        [JsonProperty("radarUnexploredHex")] public string RadarUnexploredHex { get; init; } = "#0A0B0D";
        [JsonProperty("radarWaterHex")] public string RadarWaterHex { get; init; } = "#1C3D6B";
        [JsonProperty("radarLandLowHex")] public string RadarLandLowHex { get; init; } = "#3D5738";
        [JsonProperty("radarLandHighHex")] public string RadarLandHighHex { get; init; } = "#807A70";
        [JsonProperty("radarExploredDimMul")] public float RadarExploredDimMul { get; init; } = 0.48f;
        [JsonProperty("progressVeilHex")] public string ProgressVeilHex { get; init; } = "#0D1014";
        [JsonProperty("progressVeilAlpha")] public float ProgressVeilAlpha { get; init; } = 0.62f;
        [JsonProperty("progressEdgeGlowHex")] public string ProgressEdgeGlowHex { get; init; } = "#FFE480";
        [JsonProperty("progressEdgeGlowAlpha")] public float ProgressEdgeGlowAlpha { get; init; } = 0.75f;
        [JsonProperty("progressBarHex")] public string ProgressBarHex { get; init; } = "#33D658";
        [JsonProperty("disabledCardTintHex")] public string DisabledCardTintHex { get; init; } = "#8A8E96";
        [JsonProperty("disabledDimAlpha")] public float DisabledDimAlpha { get; init; } = 0.50f;
    }

    public sealed class UiThemeTypographySpec
    {
        [JsonProperty("fontUri")] public string FontUri { get; init; }
        [JsonProperty("numericFontUri")] public string NumericFontUri { get; init; }
        [JsonProperty("fundsFontSize")] public int FundsFontSize { get; init; } = 15;
        [JsonProperty("headerFontSize")] public int HeaderFontSize { get; init; } = 13;
        [JsonProperty("countFontSize")] public int CountFontSize { get; init; } = 18;
        [JsonProperty("hotkeyFontSize")] public int HotkeyFontSize { get; init; } = 11;
        [JsonProperty("tooltipFontSize")] public int TooltipFontSize { get; init; } = 12;
        [JsonProperty("fundsBold")] public bool FundsBold { get; init; } = true;
        [JsonProperty("headerBold")] public bool HeaderBold { get; init; } = true;
        [JsonProperty("hotkeyBold")] public bool HotkeyBold { get; init; } = true;
        [JsonProperty("shadowOffsetPx")] public int ShadowOffsetPx { get; init; } = 1;
    }

    public sealed class UiThemeCardOverlaySpec
    {
        [JsonProperty("progressMode")] public string ProgressMode { get; init; } = "RadialClockwise";
        [JsonProperty("progressBarHeightPx")] public int ProgressBarHeightPx { get; init; } = 0;
    }

    public sealed class UiThemePowerMeterSpec
    {
        [JsonProperty("tickCount")] public int TickCount { get; init; } = 36;
        [JsonProperty("tickFillRatio")] public float TickFillRatio { get; init; } = 0.76f;
        [JsonProperty("tickOffAlpha")] public float TickOffAlpha { get; init; } = 0.32f;
        [JsonProperty("tightThreshold")] public int TightThreshold { get; init; } = 25;
        [JsonProperty("sliderWidthPx")] public int SliderWidthPx { get; init; } = 24;
        [JsonProperty("sliderHeightPx")] public int SliderHeightPx { get; init; } = 12;
        [JsonProperty("barInsetX")] public float BarInsetX { get; init; } = 3f;
        [JsonProperty("barInsetY")] public float BarInsetY { get; init; } = 8f;
    }

    public sealed class UiThemeLayoutSpec
    {
        [JsonProperty("uiScale")] public float UiScale { get; init; } = 0.94f;
        [JsonProperty("sidebarWidthPx")] public int SidebarWidthPx { get; init; } = 260;
        [JsonProperty("radarSizePx")] public int RadarSizePx { get; init; } = 272;
        [JsonProperty("showTopToolBar")] public bool ShowTopToolBar { get; init; } = false;
        [JsonProperty("cardCols")] public int CardCols { get; init; } = 3;
        [JsonProperty("cardRows")] public int CardRows { get; init; } = 5;
        [JsonProperty("cardWidthPx")] public int CardWidthPx { get; init; } = 78;
        [JsonProperty("cardHeightPx")] public int CardHeightPx { get; init; } = 64;
        [JsonProperty("cardGapPx")] public int CardGapPx { get; init; } = 5;
        [JsonProperty("powerBarWidthPx")] public int PowerBarWidthPx { get; init; } = 20;
        [JsonProperty("sliceBorderPx")] public int SliceBorderPx { get; init; } = 12;
        [JsonProperty("m2VerticalCapPx")] public int M2VerticalCapPx { get; init; } = 28;
        [JsonProperty("radarFrameBleedPx")] public int RadarFrameBleedPx { get; init; } = 0;
        [JsonProperty("powerFrameBleedPx")] public int PowerFrameBleedPx { get; init; } = 0;
        [JsonProperty("instrumentFrameBleedPx")] public int InstrumentFrameBleedPx { get; init; } = 0;
        [JsonProperty("fundsTextLeftPadPx")] public int FundsTextLeftPadPx { get; init; } = 0;
        [JsonProperty("showCollapseButton")] public bool ShowCollapseButton { get; init; } = false;
        [JsonProperty("showTabHotkeyBadge")] public bool ShowTabHotkeyBadge { get; init; } = true;
        [JsonProperty("hideCostWhenConstructing")] public bool HideCostWhenConstructing { get; init; } = true;
        [JsonProperty("tabIconPaddingPx")] public float TabIconPaddingPx { get; init; } = 7f;
        [JsonProperty("commandIconPaddingPx")] public float CommandIconPaddingPx { get; init; } = 4f;
    }

    public sealed class UiThemeCommandTextSpec
    {
        [JsonProperty("label")] public string Label { get; init; } = string.Empty;
        [JsonProperty("title")] public string Title { get; init; } = string.Empty;
        [JsonProperty("description")] public string Description { get; init; } = string.Empty;
    }

    public sealed class UiThemeLabelsSpec
    {
        [JsonProperty("readyBadge")] public string ReadyBadge { get; init; } = "就绪";
        [JsonProperty("primarySuffix")] public string PrimarySuffix { get; init; } = " [主要]";
        [JsonProperty("powerOfflineSuffix")] public string PowerOfflineSuffix { get; init; } = " [断电]";
        [JsonProperty("repairingSuffix")] public string RepairingSuffix { get; init; } = " [修理]";
        [JsonProperty("mixedSelectionFormat")] public string MixedSelectionFormat { get; init; } = "混合编队 ({0})";
        [JsonProperty("worldPrimaryText")] public string WorldPrimaryText { get; init; } = "主要";
        [JsonProperty("worldOfflineText")] public string WorldOfflineText { get; init; } = "断电";
        [JsonProperty("worldRepairText")] public string WorldRepairText { get; init; } = "修理中";
        [JsonProperty("fundsTitle")] public string FundsTitle { get; init; } = "资金 (Funds)";
        [JsonProperty("powerTitle")] public string PowerTitle { get; init; } = "电力仪 (Power)";
        [JsonProperty("powerOkText")] public string PowerOkText { get; init; } = "供电正常";
        [JsonProperty("powerTightText")] public string PowerTightText { get; init; } = "电力吃紧！";
        [JsonProperty("powerLowText")] public string PowerLowText { get; init; } = "低电警告！";
        [JsonProperty("pauseMenuTitle")] public string PauseMenuTitle { get; init; } = "系统菜单 (ESC)";
        [JsonProperty("pauseResumeText")] public string PauseResumeText { get; init; } = "继续游戏 (Esc)";
        [JsonProperty("pauseRestartText")] public string PauseRestartText { get; init; } = "重新开始当前地图";
        [JsonProperty("pauseToggleFogText")] public string PauseToggleFogText { get; init; } = "切换战争迷雾 (F9)";
        [JsonProperty("pauseQuitText")] public string PauseQuitText { get; init; } = "退出游戏";
        [JsonProperty("deployTitle")] public string DeployTitle { get; init; } = "部署建造厂 ({0})";
        [JsonProperty("packTitle")] public string PackTitle { get; init; } = "收纳回基地车 ({0})";
        [JsonProperty("deployDesc")] public string DeployDesc { get; init; } = ">> 按 {0} 或点击立即部署 / 收纳变形。";
        [JsonProperty("noAbilityTitle")] public string NoAbilityTitle { get; init; } = "主动技能 ({0})";
        [JsonProperty("noAbilityDesc")] public string NoAbilityDesc { get; init; } = "当前对象无额外主动技能。";
        [JsonProperty("collapseOpenLabel")] public string CollapseOpenLabel { get; init; } = "收起面板";
        [JsonProperty("collapseClosedLabel")] public string CollapseClosedLabel { get; init; } = "展开面板";
        [JsonProperty("collapseDesc")] public string CollapseDesc { get; init; } = "折叠或展开下方建造 / 编队网格面板，释放右侧战场视野。";
        [JsonProperty("commandTexts")] public Dictionary<string, UiThemeCommandTextSpec> CommandTexts { get; init; } =
            new Dictionary<string, UiThemeCommandTextSpec>(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class UiThemeTexturesSpec
    {
        [JsonProperty("m1PanelBgUri")] public string M1PanelBgUri { get; init; }
        [JsonProperty("m2PanelBgUri")] public string M2PanelBgUri { get; init; }
        [JsonProperty("m3PanelBgUri")] public string M3PanelBgUri { get; init; }
        [JsonProperty("m4PanelBgUri")] public string M4PanelBgUri { get; init; }
        [JsonProperty("windowFrameUri")] public string WindowFrameUri { get; init; }
        [JsonProperty("tooltipFrameUri")] public string TooltipFrameUri { get; init; }
        [JsonProperty("modalFrameUri")] public string ModalFrameUri { get; init; }

        [JsonProperty("buttonNormalUri")] public string ButtonNormalUri { get; init; }
        [JsonProperty("buttonAvailableUri")] public string ButtonAvailableUri { get; init; }
        [JsonProperty("buttonHoverUri")] public string ButtonHoverUri { get; init; }
        [JsonProperty("buttonActiveUri")] public string ButtonActiveUri { get; init; }

        [JsonProperty("radarBgUri")] public string RadarBgUri { get; init; }
        [JsonProperty("radarFrameUri")] public string RadarFrameUri { get; init; }
        [JsonProperty("fundsBgUri")] public string FundsBgUri { get; init; }
        [JsonProperty("powerBarFrameUri")] public string PowerBarFrameUri { get; init; }
        [JsonProperty("powerBarFillUri")] public string PowerBarFillUri { get; init; }
        [JsonProperty("powerSliderUri")] public string PowerSliderUri { get; init; }
        [JsonProperty("titleBarFrameUri")] public string TitleBarFrameUri { get; init; }
        [JsonProperty("hpBarFillUri")] public string HpBarFillUri { get; init; }
        [JsonProperty("portraitFrameUri")] public string PortraitFrameUri { get; init; }
        [JsonProperty("emptySlotUri")] public string EmptySlotUri { get; init; }
        [JsonProperty("cardFrameUri")] public string CardFrameUri { get; init; }
        [JsonProperty("cardHoverFrameUri")] public string CardHoverFrameUri { get; init; }
        [JsonProperty("cardSelectedFrameUri")] public string CardSelectedFrameUri { get; init; }
        [JsonProperty("progressVeilUri")] public string ProgressVeilUri { get; init; }

        [JsonProperty("cursorSellUri")] public string CursorSellUri { get; init; }
        [JsonProperty("cursorPowerUri")] public string CursorPowerUri { get; init; }
        [JsonProperty("cursorRepairUri")] public string CursorRepairUri { get; init; }

        [JsonProperty("factionEmblemUri")] public string FactionEmblemUri { get; init; }
        [JsonProperty("collapseIconUri")] public string CollapseIconUri { get; init; }
        [JsonProperty("collapseIconOnUri")] public string CollapseIconOnUri { get; init; }
        [JsonProperty("categoryIconUris")] public Dictionary<string, string> CategoryIconUris { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        [JsonProperty("categoryIconOnUris")] public Dictionary<string, string> CategoryIconOnUris { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        [JsonProperty("toolIconUris")] public Dictionary<string, string> ToolIconUris { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        [JsonProperty("skillIconUris")] public Dictionary<string, string> SkillIconUris { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        [JsonProperty("auxButtonUris")] public Dictionary<string, string> AuxButtonUris { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        [JsonProperty("worldStatusIconUris")] public Dictionary<string, string> WorldStatusIconUris { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class UiThemeSpec : IIdentifiableSpec
    {
        [JsonProperty("schemaVersion")] public int SchemaVersion { get; init; } = 1;
        [JsonProperty("id")] public string Id { get; init; } = string.Empty;
        [JsonProperty("extends")] public string Extends { get; init; }
        [JsonProperty("displayName")] public string DisplayName { get; init; } = string.Empty;
        [JsonProperty("colors")] public UiThemeColorsSpec Colors { get; init; } = new UiThemeColorsSpec();
        [JsonProperty("typography")] public UiThemeTypographySpec Typography { get; init; } = new UiThemeTypographySpec();
        [JsonProperty("cardOverlay")] public UiThemeCardOverlaySpec CardOverlay { get; init; } = new UiThemeCardOverlaySpec();
        [JsonProperty("powerMeter")] public UiThemePowerMeterSpec PowerMeter { get; init; } = new UiThemePowerMeterSpec();
        [JsonProperty("layout")] public UiThemeLayoutSpec Layout { get; init; } = new UiThemeLayoutSpec();
        [JsonProperty("labels")] public UiThemeLabelsSpec Labels { get; init; } = new UiThemeLabelsSpec();
        [JsonProperty("textures")] public UiThemeTexturesSpec Textures { get; init; } = new UiThemeTexturesSpec();
    }
}
