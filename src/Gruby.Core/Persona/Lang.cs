using System.Text.RegularExpressions;

namespace Gruby.Core.Persona;

/// <summary>Cheap language hints (no model call).</summary>
public static class Lang
{
    private static readonly Regex SkLetters = new("[ľĺŕšťžýňôäčďěřůŠŤŽČĽŇ]", RegexOptions.Compiled);
    private static readonly Regex SkWords = new(
        @"\b(som|nie|áno|ano|ako|ďakujem|dakujem|prosím|prosim|teraz|môžem|mozem|hneď|hned|ideme|jasné|jasne|ahoj|čo|co|kde|preco|prečo|lebo|alebo|ešte|este|už|uz|dobre|tak|mám|mam|máš|mas|si|sa|je|to|ja|ty|ale|vsetko|všetko|pusti|otvor|zastav|daj)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Slovak (or Czech) text: its letters, or at least two common Slovak words.</summary>
    public static bool LooksSlovak(string text) =>
        SkLetters.IsMatch(text) || SkWords.Matches(text).Count >= Math.Min(2, Math.Max(1, text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length / 2));
}
