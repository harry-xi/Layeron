using Aprillz.MewUI;
using Layeron.App.Host;
using Layeron.App.Settings;
using Layeron.Contracts;
using Layeron.Localization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Layeron.App.Test;

[TestClass]
public sealed class LocalizationTests
{
    [TestMethod]
    public void Bundled_zh_cn_language_file_contains_complete_translation_catalog()
    {
        var localesDirectory = Path.Combine(AppContext.BaseDirectory, "locales");
        Assert.IsTrue(
            File.Exists(Path.Combine(localesDirectory, "zh-CN.json")),
            $"Expected bundled language file at {localesDirectory}; app Locales content must flow to test output.");

        var log = new TestPluginLog();
        var localization = LocalizationBootstrap.Create(log, [localesDirectory]);
        Assert.IsTrue(localization.SetLanguage("zh-CN"));
        Assert.AreEqual("就绪", localization.T("app.status.ready", "Ready"));
        Assert.AreEqual("已打开 demo.layeron", localization.T("app.status.opened", "Opened {0}", "demo.layeron"));
        Assert.AreEqual("Grayscale Mapping Curve", localization.T(
            "missing.key",
            "Grayscale Mapping Curve"));
        Assert.IsTrue(localization.AvailableLanguages.Any(language => language.CultureName == "zh-CN"));
        Assert.IsTrue(log.Warnings.Count == 0, string.Join("\n", log.Warnings));
    }

    [TestMethod]
    [DoNotParallelize]
    public void Mewui_framework_strings_follow_active_language_catalog()
    {
        var log = new TestPluginLog();
        var localization = LocalizationBootstrap.Create(log, [Path.Combine(AppContext.BaseDirectory, "locales")]);
        try
        {
            Assert.IsTrue(localization.SetLanguage("zh-CN"));
            MewUIStringLocalizer.Apply(localization);

            Assert.AreEqual("确定(_O)", MewUIStrings.CommonOK.Value);
            Assert.AreEqual("取消(_C)", MewUIStrings.CommonCancel.Value);
            Assert.AreEqual("错误", MewUIStrings.PromptError.Value);
            Assert.AreEqual("正在中止...", MewUIStrings.BusyIndicatorAborting.Value);
            Assert.AreEqual("复制(_C)", MewUIStrings.CommandCopy.Value);
            Assert.AreEqual(MewUIStrings.CommandCopy.Value, MewUIStrings.TextBoxContextMenuCopy.Value);
            Assert.AreEqual("文件对话框", MewUIStrings.FileDialogTitleFallback.Value);
            Assert.AreEqual("修改日期", MewUIStrings.FileDialogColumnModified.Value);
            Assert.AreEqual("此电脑", MewUIStrings.SidebarThisPC.Value);
            Assert.AreEqual("主文件夹", MewUIStrings.FolderHome.Value);
            Assert.AreEqual("十六进制", MewUIStrings.ColorPickerHex.Value);
            Assert.IsEmpty(log.Warnings, string.Join("\n", log.Warnings));

            // Applying the default English catalog restores MewUI's built-in defaults.
            var english = new LocalizationService();
            MewUIStringLocalizer.Apply(english);
            Assert.AreEqual("_OK", MewUIStrings.CommonOK.Value);
            Assert.AreEqual("File Dialog", MewUIStrings.FileDialogTitleFallback.Value);
            Assert.AreEqual("_Copy", MewUIStrings.TextBoxContextMenuCopy.Value);
        }
        finally
        {
            MewUIStrings.ResetToDefaults();
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public void Switching_global_localization_translates_builtin_settings_metadata()
    {
        var previous = I18n.Current;
        var options = new LocalizationOptions();
        options.Sources.Add(new JsonLanguageFileSource(Path.Combine(AppContext.BaseDirectory, "locales")));
        var localization = new LocalizationService(options);
        try
        {
            Assert.IsTrue(localization.SetLanguage("zh-CN"));
            I18n.Use(localization);

            var descriptor = SettingsSchema.Describe(typeof(AppearanceSettings), id: SettingsKeys.Host("appearance"));
            Assert.AreEqual("外观", descriptor.Title);
            CollectionAssert.AreEqual(
                new[] { "跟随系统", "浅色", "深色" },
                descriptor.Groups.SelectMany(group => group.Fields).First().Options.Select(option => option.Label).ToArray());
            Assert.AreEqual("外观", I18n.T("settings.appearance.title", "Appearance"));
            Assert.AreEqual("Fallback", localization.T("missing.key", "Fallback"));
        }
        finally
        {
            I18n.Use(previous);
        }
    }
}
