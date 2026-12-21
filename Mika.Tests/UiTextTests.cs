using Mika.Core;
using System.Text.RegularExpressions;

namespace Mika.Tests;

public class UiTextTests
{
    [Theory]
    [InlineData("zh-CN", "zh-CN")]
    [InlineData("zh-Hans-SG", "zh-CN")]
    [InlineData("zh-Hant", "zh-TW")]
    [InlineData("zh-TW", "zh-TW")]
    [InlineData("zh-Hant-HK", "zh-HK")]
    [InlineData("zh-MO", "zh-HK")]
    [InlineData("ja-JP", "ja")]
    [InlineData("es-MX", "es")]
    [InlineData("en-GB", "en")]
    [InlineData("fr-FR", "en")]
    public void ResolvesRegionalVariants(string language, string expected) =>
        Assert.Equal(expected, UiText.Resolve([language]));

    [Fact]
    public void HonorsWindowsPreferenceOrder()
    {
        Assert.Equal("ja", UiText.Resolve(["de-DE", "ja-JP", "en-US"]));
        Assert.Equal("en", UiText.Resolve([]));
        Assert.Equal("資源回收筒", UiText.Load("zh-TW")[Browser.Bin]);
        Assert.Equal("資源回收箱", UiText.Load("zh-HK")[Browser.Bin]);
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("zh-TW")]
    [InlineData("zh-HK")]
    [InlineData("en")]
    [InlineData("ja")]
    [InlineData("es")]
    public void EveryTranslationPreservesPlaceholders(string language)
    {
        static string[] Tokens(string value) =>
            Regex.Matches(value, @"\{[^{}]+\}").Select(m => m.Value).Order().ToArray();

        var translations = UiText.Load(language);
        Assert.Contains("显示系统菜单", translations.Keys);
        foreach (var (key, text) in translations)
        {
            Assert.False(string.IsNullOrWhiteSpace(text), key);
            Assert.Equal(Tokens(key), Tokens(text));
            if (Regex.IsMatch(key, @"\{\d")) System.Text.CompositeFormat.Parse(text);
        }
    }
}
