using Layeron.Localization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Layeron.Localization.Test;

[TestClass]
public sealed class LocalizationServiceTests
{
    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Root = Path.Combine(Path.GetTempPath(), "LayeronLocalizationTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [TestMethod]
    public void Default_language_uses_inline_english_without_any_language_file()
    {
        var service = new LocalizationService();

        Assert.AreEqual("en", service.DefaultCultureName);
        Assert.AreEqual("en", service.CurrentCultureName);
        Assert.AreEqual("Ready", service.T("app.status.ready", "Ready"));
        Assert.AreEqual("Opened report.layeron", service.T("app.status.opened", "Opened {0}", "report.layeron"));
        Assert.IsFalse(service.TryGet("app.status.ready", out _));
        Assert.AreEqual(1, service.AvailableLanguages.Count);
        Assert.AreEqual("en", service.AvailableLanguages[0].CultureName);
        Assert.AreEqual("English", service.AvailableLanguages[0].DisplayName);
    }

    [TestMethod]
    public void Json_language_file_translates_keys_and_falls_back_to_english_for_missing_keys()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(
            Path.Combine(temp.Root, "fr.json"),
            """
            {
              "culture": "fr",
              "displayName": "Français",
              "strings": {
                "app.status.ready": "Prêt",
                "app.status.opened": "Ouvert : {0}"
              }
            }
            """);

        var warnings = new List<string>();
        var options = new LocalizationOptions { Warn = warnings.Add };
        options.Sources.Add(new JsonLanguageFileSource(temp.Root, warn: warnings.Add));
        var service = new LocalizationService(options);

        Assert.IsTrue(service.SetLanguage("fr"));
        Assert.AreEqual("fr", service.CurrentCultureName);
        Assert.AreEqual("Prêt", service.T("app.status.ready", "Ready"));
        Assert.AreEqual("Ouvert : rapport.layeron", service.T("app.status.opened", "Opened {0}", "rapport.layeron"));
        Assert.AreEqual("Unbound", service.T("common.unbound", "Unbound"));
        Assert.AreEqual("Français", service.AvailableLanguages.Single(language => language.CultureName == "fr").DisplayName);
        Assert.AreEqual(0, warnings.Count);
    }

    [TestMethod]
    public void Regional_language_falls_back_to_parent_catalog_and_unsupported_language_falls_back_to_default()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(
            Path.Combine(temp.Root, "fr.json"),
            """
            { "culture": "fr", "strings": { "app.status.ready": "Prêt" } }
            """);

        var options = new LocalizationOptions();
        options.Sources.Add(new JsonLanguageFileSource(temp.Root));
        var service = new LocalizationService(options);

        Assert.IsTrue(service.SetLanguage("fr-CA"));
        Assert.AreEqual("fr", service.CurrentCultureName);
        Assert.AreEqual("Prêt", service.T("app.status.ready", "Ready"));

        Assert.IsFalse(service.SetLanguage("xx-YY"));
        Assert.AreEqual("en", service.CurrentCultureName);
        Assert.AreEqual("Ready", service.T("app.status.ready", "Ready"));
    }

    [TestMethod]
    public void Invalid_translation_format_falls_back_to_inline_english_and_reports_warning()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(
            Path.Combine(temp.Root, "de.json"),
            """
            {
              "culture": "de",
              "strings": {
                "app.status.opened": "Geöffnet: {1}",
                "app.status.ready": "Bereit"
              }
            }
            """);

        var warnings = new List<string>();
        var options = new LocalizationOptions { Warn = warnings.Add };
        options.Sources.Add(new JsonLanguageFileSource(temp.Root, warn: warnings.Add));
        var service = new LocalizationService(options);
        Assert.IsTrue(service.SetLanguage("de"));

        Assert.AreEqual("Opened a.layeron", service.T("app.status.opened", "Opened {0}", "a.layeron"));
        Assert.AreEqual("Bereit", service.T("app.status.ready", "Ready"));
        Assert.IsTrue(warnings.Any(warning => warning.Contains("invalid format string", StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public void Malformed_files_are_reported_without_blocking_valid_languages()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(Path.Combine(temp.Root, "broken.json"), "{ not json");
        File.WriteAllText(
            Path.Combine(temp.Root, "es.json"),
            """
            {
              "culture": "es",
              "strings": {
                "app.status.ready": "Listo"
              }
            }
            """);

        var warnings = new List<string>();
        var options = new LocalizationOptions { Warn = warnings.Add };
        options.Sources.Add(new JsonLanguageFileSource(temp.Root, warn: warnings.Add));
        var service = new LocalizationService(options);

        Assert.IsTrue(warnings.Any(warning => warning.Contains("broken.json", StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue(service.SetLanguage("es"));
        Assert.AreEqual("Listo", service.T("app.status.ready", "Ready"));
    }

    [TestMethod]
    public void Reload_sources_discovers_language_files_added_after_startup()
    {
        using var temp = new TempDirectory();
        var options = new LocalizationOptions();
        options.Sources.Add(new JsonLanguageFileSource(temp.Root));
        var service = new LocalizationService(options);

        Assert.IsFalse(service.SetLanguage("ja"));

        File.WriteAllText(
            Path.Combine(temp.Root, "ja.json"),
            """
            {
              "culture": "ja",
              "displayName": "日本語",
              "strings": { "app.status.ready": "準備完了" }
            }
            """);
        service.ReloadSources();

        Assert.IsTrue(service.SetLanguage("ja"));
        Assert.AreEqual("準備完了", service.T("app.status.ready", "Ready"));
    }

    [TestMethod]
    public void Flat_json_map_without_strings_object_is_supported()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(
            Path.Combine(temp.Root, "it.json"),
            """
            {
              "displayName": "Italiano",
              "app.status.ready": "Pronto"
            }
            """);

        var options = new LocalizationOptions();
        options.Sources.Add(new JsonLanguageFileSource(temp.Root));
        var service = new LocalizationService(options);

        Assert.IsTrue(service.SetLanguage("it"));
        Assert.AreEqual("Pronto", service.T("app.status.ready", "Ready"));
    }
}
