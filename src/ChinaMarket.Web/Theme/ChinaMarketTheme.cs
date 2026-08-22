using MudBlazor;

namespace ChinaMarket.Web.Theme;

/// <summary>Tema centralizado do dashboard (arquitetura §6.1): paletas clara/escura e tipografia Inter.</summary>
public static class ChinaMarketTheme
{
    public static readonly MudTheme Default = new()
    {
        PaletteLight = new PaletteLight
        {
            Primary = "#0B5FFF",
            Secondary = "#FF6B00",
            Tertiary = "#00A884",
            AppbarBackground = "#0B2545",
            AppbarText = "#FFFFFF",
            DrawerBackground = "#F7F9FC",
            Background = "#F2F4F8",
            Surface = "#FFFFFF",
            Success = "#1B9E4B",
            Warning = "#F5A623",
            Error = "#D7263D",
            Info = "#2F80ED",
        },
        PaletteDark = new PaletteDark
        {
            Primary = "#4D8BFF",
            Secondary = "#FF8A3D",
            Tertiary = "#2BC4A3",
            AppbarBackground = "#0B1220",
            DrawerBackground = "#111827",
            Background = "#0F172A",
            Surface = "#1E293B",
            Success = "#34D399",
            Warning = "#FBBF24",
            Error = "#F87171",
        },
        Typography = new Typography
        {
            Default = new DefaultTypography { FontFamily = ["Inter", "Roboto", "Helvetica", "Arial", "sans-serif"] },
            H5 = new H5Typography { FontWeight = "600" },
            H6 = new H6Typography { FontWeight = "600" },
        },
        LayoutProperties = new LayoutProperties { DrawerWidthLeft = "250px", AppbarHeight = "56px" },
    };
}
