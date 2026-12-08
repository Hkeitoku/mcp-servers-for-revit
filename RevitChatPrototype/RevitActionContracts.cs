using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace RevitChatPrototype;

internal sealed record RevitElementRef(long Id, string UniqueId);
internal sealed record RevitTarget(string ModelKey, string DocumentTitle, string Label, IReadOnlyList<RevitElementRef> Elements);
internal sealed record RevitActionResult(string Text, RevitTarget? Elements = null);
internal sealed record WallHeightPreview(RevitTarget Target, double NewMillimeters, IReadOnlyList<double> PreviousInternal, string Summary);

internal static class WallTargetCommands
{
    private static readonly Regex Length = new(
        @"^(?:この|選択中の|選んだ)?壁(?:の)?(?:長さ|延長)(?:(?:を|の)?(?:合計|集計)(?:して|を教えて)?|を教えて|は)?[?？。!！]*$",
        RegexOptions.CultureInvariant);
    private static readonly Regex Height = new(
        @"^(?:この|選択中の|選んだ)?壁(?:の)?高さを(?<amount>[0-9]+(?:\.[0-9]+)?)(?<unit>mm|cm|m)に(?:して|変更して|設定して)(?:ください)?[?？。!！]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsLengthQuestion(string prompt) => Length.IsMatch(Normalize(prompt));

    public static bool TryHeight(string prompt, out double millimeters)
    {
        millimeters = 0;
        Match match = Height.Match(Normalize(prompt));
        if (!match.Success || !double.TryParse(match.Groups["amount"].Value, NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out double amount))
            return false;
        millimeters = amount * (match.Groups["unit"].Value.ToLowerInvariant() switch { "m" => 1000, "cm" => 10, _ => 1 });
        return true;
    }

    private static string Normalize(string prompt) => Regex.Replace(prompt.Normalize(NormalizationForm.FormKC), @"\s+", "");
}
