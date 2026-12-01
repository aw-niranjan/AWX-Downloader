using System.Text.Json;
using System.Text.RegularExpressions;

namespace AWXDownloader.Tests;

/// <summary>
/// Every shipped language must translate every phrase the app can show. The English file is
/// produced by tools/extract-strings.mjs; run that after changing any text in the app.
/// </summary>
public class LanguageFileTests
{
    private static string LanguagesFolder()
    {
        var folder = AppContext.BaseDirectory;
        while (folder is not null && !Directory.Exists(Path.Combine(folder, "src", "AWXDownloader.App", "Languages"))) folder = Path.GetDirectoryName(folder);
        Assert.NotNull(folder);
        return Path.Combine(folder!, "src", "AWXDownloader.App", "Languages");
    }

    private static Dictionary<string, string> Strings(string file)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(file));
        Assert.False(string.IsNullOrWhiteSpace(document.RootElement.GetProperty("name").GetString()), $"{Path.GetFileName(file)} has no language name");
        return document.RootElement.GetProperty("strings").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "");
    }

    private static string Placeholders(string text) =>
        string.Join(",", Regex.Matches(text, @"\{[0-9a-z]+\}").Select(m => m.Value).OrderBy(v => v, StringComparer.Ordinal));

    public static IEnumerable<object[]> Translations() =>
        Directory.GetFiles(LanguagesFolder(), "*.json").Where(f => Path.GetFileNameWithoutExtension(f) != "en").Select(f => new object[] { Path.GetFileName(f) });

    [Fact]
    public void There_is_an_english_template_and_at_least_one_translation()
    {
        Assert.True(Strings(Path.Combine(LanguagesFolder(), "en.json")).Count > 300);
        Assert.NotEmpty(Translations());
    }

    [Theory]
    [MemberData(nameof(Translations))]
    public void A_translation_covers_every_phrase_and_keeps_every_placeholder(string fileName)
    {
        var english = Strings(Path.Combine(LanguagesFolder(), "en.json"));
        var translated = Strings(Path.Combine(LanguagesFolder(), fileName));

        Assert.Empty(english.Keys.Except(translated.Keys));   // nothing left in English
        Assert.Empty(translated.Keys.Except(english.Keys));   // nothing stale that the app no longer shows
        Assert.All(translated, pair => Assert.False(string.IsNullOrWhiteSpace(pair.Value), $"\"{pair.Key}\" has an empty translation"));
        // A lost or renamed {0} would make the app fail, or show the wrong value, when it fills the phrase in.
        Assert.All(translated, pair => Assert.Equal(Placeholders(pair.Key), Placeholders(pair.Value)));
    }
}
