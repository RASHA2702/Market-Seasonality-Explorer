using Microsoft.Playwright;

namespace FiatCryptoGateway.Browser.Tests;

/// <summary>Whether what a page shows fits the screen, and can be read on it.</summary>
internal static class Looks
{
    // A desk, a phone, and a phone that is as small as they come.
    private static readonly int[] Widths = [1280, 390, 320];

    // As the machine's font sets them, and as far apart as people may set them (WCAG 2.2, 1.4.12). Fonts differ in width from machine to machine, too.
    private static readonly string[] Letters = ["normal", "0.12em"];

    // Whatever ends beyond the screen, or is wider than the box it is in. A table may be scrolled sideways inside its own box.
    private const string TooWide = """
        (width) => {
          const shown = [...document.querySelectorAll('body, body *')].filter((part) => part.getClientRects().length && !part.parentElement?.closest('.table-scroll, .scroll'));
          const name = (part) => part.tagName.toLowerCase() + ' in #' + (part.closest('[id]')?.id ?? 'nothing') + ' "' + part.textContent.trim().slice(0, 40) + '"';
          const beyond = shown.filter((part) => { const { left, right } = part.getBoundingClientRect(); return right > width + 0.5 || left < -0.5; });
          const spilling = shown.filter((part) => part.matches('main, section, form, .card, .item, td, li, dd') && part.scrollWidth > part.clientWidth + 1);
          return [...beyond.map((part) => name(part) + ' ends at ' + Math.round(part.getBoundingClientRect().right)), ...spilling.map((part) => name(part) + ' is wider than its box')].slice(0, 5);
        }
        """;

    // Text too close in colour to what is really behind it: below 4.5 to 1, or 3 to 1 for large text (WCAG 2.2, 1.4.3). See-through colours are blended.
    private const string TooFaint = """
        () => {
          const parse = (colour) => {
            const parts = colour.match(/-?[\d.]+(?:e-?\d+)?/g).map(Number);
            return { rgb: parts.slice(0, 3).map((part) => (colour.startsWith('color(') ? part * 255 : part)), alpha: parts[3] ?? 1 };
          };
          const over = (top, under) => top.rgb.map((part, i) => part * top.alpha + under[i] * (1 - top.alpha));
          const behind = (part) => {
            const layers = [];
            for (let on = part; on; on = on.parentElement) {
              const colour = parse(getComputedStyle(on).backgroundColor);
              if (colour.alpha) { layers.unshift(colour); }
              if (colour.alpha === 1) { break; }
            }
            return layers.reduce((under, layer) => over(layer, under), [255, 255, 255]);
          };
          const light = (rgb) => rgb.map((part) => part / 255).map((share) => (share <= 0.04045 ? share / 12.92 : ((share + 0.055) / 1.055) ** 2.4))
            .reduce((sum, share, i) => sum + share * [0.2126, 0.7152, 0.0722][i], 0);
          const faint = [];
          for (const part of document.querySelectorAll('body *')) {
            if (!part.getClientRects().length || ![...part.childNodes].some((node) => node.nodeType === Node.TEXT_NODE && node.textContent.trim())) { continue; }
            const style = getComputedStyle(part);
            const under = behind(part);
            const [low, high] = [light(over(parse(style.color), under)), light(under)].sort((a, b) => a - b);
            const ratio = (high + 0.05) / (low + 0.05);
            const size = parseFloat(style.fontSize);
            if (ratio < (size >= 24 || (size >= 18.66 && Number(style.fontWeight) >= 700) ? 3 : 4.5)) {
              faint.push(part.tagName.toLowerCase() + '.' + part.className + ' "' + part.textContent.trim().slice(0, 40) + '" has ' + ratio.toFixed(2) + ' to 1');
            }
          }
          return [...new Set(faint)].slice(0, 5);
        }
        """;

    /// <summary>Everything the page shows now fits every screen, and can be read in light and in dark colours. What can be opened on it is opened first.</summary>
    public static async Task LooksRightAsync(this Visitor it, string what)
    {
        await it.Page.EvaluateAsync("() => document.querySelectorAll('details').forEach((part) => { part.open = true; })");
        var wrong = new List<string>();
        foreach (var width in Widths)
        {
            await it.Page.SetViewportSizeAsync(width, 800);
            foreach (var letters in Letters)
            {
                await it.Page.EvaluateAsync("(space) => { document.documentElement.style.letterSpacing = space; }", letters);
                wrong.AddRange((await it.Page.EvaluateAsync<string[]>(TooWide, width)).Select(part => $"{width} wide, letters {letters}: {part}"));
            }
        }

        foreach (var colours in new[] { ColorScheme.Dark, ColorScheme.Light })
        {
            await it.Page.EmulateMediaAsync(new() { ColorScheme = colours });
            wrong.AddRange((await it.Page.EvaluateAsync<string[]>(TooFaint)).Select(part => $"{colours}: {part}"));
        }

        Assert.True(wrong.Count == 0, $"{what} does not look right.\n{string.Join('\n', wrong)}");
    }
}
