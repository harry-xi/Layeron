namespace Layeron.App.Settings;

/// <summary>Persisted language selection. Applied on the next application start.</summary>
public sealed class LanguageSettings
{
    public const string SectionId = "language";
    public const string DefaultCulture = "en";

    public string Culture { get; set; } = DefaultCulture;
}
