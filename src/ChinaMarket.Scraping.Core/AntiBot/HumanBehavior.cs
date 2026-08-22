using Microsoft.Playwright;

namespace ChinaMarket.Scraping.Core.AntiBot;

/// <summary>Comportamento humano simulado: scroll, mouse e digitação com ritmo (§5.1 C2).</summary>
public static class HumanBehavior
{
    /// <summary>Scroll em passos irregulares com pausas curtas.</summary>
    public static async Task ScrollLikeHumanAsync(IPage page, int steps = 6, CancellationToken ct = default)
    {
        for (var i = 0; i < steps; i++)
        {
            await page.Mouse.WheelAsync(0, Random.Shared.Next(250, 700));
            await HumanDelay.RandomAsync(300, 1200, ct);
        }
    }

    /// <summary>Move o mouse para um ponto aleatório do viewport em passos suaves.</summary>
    public static async Task MoveMouseAsync(IPage page, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var vp = page.ViewportSize ?? new() { Width = 1366, Height = 768 };
        await page.Mouse.MoveAsync(
            Random.Shared.Next(50, vp.Width - 50),
            Random.Shared.Next(50, vp.Height - 50),
            new() { Steps = Random.Shared.Next(8, 25) });
    }

    /// <summary>Digita caractere a caractere com atraso variável (60–180 ms).</summary>
    public static async Task TypeLikeHumanAsync(ILocator input, string text, CancellationToken ct = default)
    {
        await input.ClickAsync();
        foreach (var ch in text)
        {
            ct.ThrowIfCancellationRequested();
            await input.PressSequentiallyAsync(ch.ToString(), new() { Delay = Random.Shared.Next(60, 180) });
        }
    }
}
