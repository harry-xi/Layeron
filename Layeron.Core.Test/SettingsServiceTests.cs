using System.Text.Json.Nodes;
using Layeron.Contracts;
using Layeron.Core;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Layeron.Core.Test;

public enum TestSettingsMode
{
    Auto,
    Manual,
}

public sealed class TestSettings
{
    public bool Enabled { get; set; } = true;

    public string Name { get; set; } = "default";

    public int Count { get; set; } = 1;

    public TestSettingsMode Mode { get; set; } = TestSettingsMode.Auto;

    public double Level { get; set; } = 2.5;
}

public sealed class OtherTestSettings
{
    public int Count { get; set; }
}

[TestClass]
public sealed class SettingsServiceTests
{
    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Root = Path.Combine(Path.GetTempPath(), "LayeronSettingsTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public string SettingsPath => Path.Combine(Root, "settings.json");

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

    private static JsonObject ReadDocument(string path) =>
        (JsonObject)(JsonNode.Parse(File.ReadAllText(path)) ?? throw new InvalidOperationException("Empty JSON."));

    private static JsonObject Section(JsonObject root, string key) =>
        (JsonObject)root["sections"]![key]!;

    [TestMethod]
    public void Persists_only_overrides_and_preserves_unknown_json()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(temp.SettingsPath, """
        {
          "version": 1,
          "sections": {
            "app.demo": { "count": 5, "legacy": "keep" },
            "plugin.other.options": { "flag": true }
          }
        }
        """);

        var warnings = new List<string>();
        using (var service = new SettingsService(temp.SettingsPath, TimeSpan.Zero, warnings.Add))
        {
            using (var section = service.GetSection("app.demo", new TestSettings()))
            {
                Assert.AreEqual(5, section.Value.Count);
                Assert.IsTrue(section.Value.Enabled);
                Assert.AreEqual("default", section.Value.Name);
                Assert.AreEqual(TestSettingsMode.Auto, section.Value.Mode);
                Assert.AreEqual(2.5, section.Value.Level);

                section.Update(value =>
                {
                    value.Count = 7;
                    value.Mode = TestSettingsMode.Manual;
                });
                service.Flush();

                var document = ReadDocument(temp.SettingsPath);
                var demo = Section(document, "app.demo");
                Assert.AreEqual(1, (int)document["version"]!);
                Assert.AreEqual(7, (int)demo["count"]!);
                Assert.AreEqual("Manual", (string?)demo["mode"]);
                Assert.IsFalse(demo.ContainsKey("enabled"));
                Assert.IsFalse(demo.ContainsKey("name"));
                Assert.IsFalse(demo.ContainsKey("level"));
                Assert.AreEqual("keep", (string?)demo["legacy"]);
                Assert.IsTrue((bool)Section(document, "plugin.other.options")["flag"]!);
            }

            using (var reopened = service.GetSection("app.demo", new TestSettings()))
            {
                Assert.AreEqual(7, reopened.Value.Count);
                Assert.AreEqual(TestSettingsMode.Manual, reopened.Value.Mode);
                Assert.IsTrue(reopened.Value.Enabled);

                reopened.SetValue("Name", "changed");
                service.Flush();
                Assert.AreEqual("keep", (string?)Section(ReadDocument(temp.SettingsPath), "app.demo")["legacy"]);

                reopened.Reset();
                service.Flush();
                var reset = Section(ReadDocument(temp.SettingsPath), "app.demo");
                Assert.IsFalse(reset.ContainsKey("count"));
                Assert.IsFalse(reset.ContainsKey("mode"));
                Assert.IsFalse(reset.ContainsKey("name"));
                Assert.AreEqual("keep", (string?)reset["legacy"]);
            }
        }

        Assert.IsEmpty(warnings);
    }

    [TestMethod]
    public void Reopening_a_new_service_reads_persisted_values()
    {
        using var temp = new TempDirectory();
        using (var service = new SettingsService(temp.SettingsPath, TimeSpan.Zero))
        {
            using var section = service.GetSection("app.demo", new TestSettings());
            section.Update(value =>
            {
                value.Count = 42;
                value.Name = "persisted";
                value.Level = 0.25;
            });
            service.Flush();
        }

        using (var service = new SettingsService(temp.SettingsPath, TimeSpan.Zero))
        {
            using var section = service.GetSection("app.demo", new TestSettings());
            Assert.AreEqual(42, section.Value.Count);
            Assert.AreEqual("persisted", section.Value.Name);
            Assert.AreEqual(0.25, section.Value.Level);
            Assert.IsTrue(section.Value.Enabled);
        }
    }

    [TestMethod]
    public void Shared_handles_notify_all_listeners_and_release_entries()
    {
        using var temp = new TempDirectory();
        using var service = new SettingsService(temp.SettingsPath, TimeSpan.Zero);
        var sectionEventsA = 0;
        var sectionEventsB = 0;
        var serviceEvents = new List<string>();

        var handleA = service.GetSection("app.demo", new TestSettings());
        handleA.Changed += (_, _) => sectionEventsA++;
        service.Changed += (_, args) => serviceEvents.Add(args.Key);

        var handleB = service.GetSection("app.demo", new TestSettings());
        handleB.Changed += (_, _) => sectionEventsB++;

        Assert.IsTrue(handleA.SetValue("Count", 10));
        Assert.AreEqual(10, handleB.Value.Count);
        Assert.AreEqual(1, sectionEventsA);
        Assert.AreEqual(1, sectionEventsB);
        CollectionAssert.AreEqual(new[] { "app.demo" }, serviceEvents);

        Assert.IsFalse(handleA.SetValue("Count", 10.0));
        Assert.AreEqual(1, sectionEventsA);
        Assert.AreEqual(1, serviceEvents.Count);

        handleB.Update(value => value.Name = "updated");
        Assert.AreEqual("updated", handleA.Value.Name);
        Assert.AreEqual(2, sectionEventsA);
        Assert.AreEqual(2, sectionEventsB);

        handleA.Reset();
        Assert.IsTrue(handleB.Value.Enabled);
        Assert.AreEqual(1, handleB.Value.Count);
        Assert.AreEqual("default", handleB.Value.Name);
        Assert.AreEqual(3, sectionEventsA);

        Assert.Throws<InvalidOperationException>(() =>
            service.GetSection<OtherTestSettings>("app.demo", new OtherTestSettings()));
        Assert.Throws<ArgumentException>(() =>
            handleB.SetValue("Missing", 1));
        Assert.Throws<InvalidOperationException>(() =>
            handleB.SetValue("Count", "not-a-number"));
        Assert.AreEqual(1, handleB.Value.Count);

        handleA.Dispose();
        handleA.Dispose();
        Assert.IsTrue(handleB.SetValue("Count", 3));
        handleB.Dispose();
        handleB.Dispose();

        using var reopened = service.GetSection("app.demo", new TestSettings());
        Assert.AreEqual(3, reopened.Value.Count);
    }

    [TestMethod]
    public void Invalid_persisted_values_fall_back_without_discarding_valid_fields()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(temp.SettingsPath, """
        {
          "version": 1,
          "sections": {
            "app.demo": {
              "count": "not-an-int",
              "name": "valid",
              "mode": "Bogus",
              "enabled": false
            }
          }
        }
        """);

        var warnings = new List<string>();
        using (var service = new SettingsService(temp.SettingsPath, TimeSpan.Zero, warnings.Add))
        using (var section = service.GetSection("app.demo", new TestSettings()))
        {
            Assert.AreEqual(1, section.Value.Count);
            Assert.AreEqual("valid", section.Value.Name);
            Assert.AreEqual(TestSettingsMode.Auto, section.Value.Mode);
            Assert.IsFalse(section.Value.Enabled);
        }

        Assert.IsTrue(warnings.Any(warning => warning.Contains("count", StringComparison.Ordinal)));
        Assert.IsTrue(warnings.Any(warning => warning.Contains("mode", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void Corrupt_file_is_backed_up_and_replaced_on_next_save()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(temp.SettingsPath, "{ this is not json");

        var warnings = new List<string>();
        using (var service = new SettingsService(temp.SettingsPath, TimeSpan.Zero, warnings.Add))
        {
            using var section = service.GetSection("app.demo", new TestSettings());
            Assert.AreEqual(1, section.Value.Count);
            section.SetValue("Count", 2);
            service.Flush();
        }

        Assert.IsTrue(warnings.Any(warning => warning.Contains("unreadable", StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue(Directory.GetFiles(temp.Root, "settings.json.corrupt-*.json").Length == 1);
        var document = ReadDocument(temp.SettingsPath);
        Assert.AreEqual(2, (int)Section(document, "app.demo")["count"]!);
    }

    [TestMethod]
    public void Flush_and_dispose_write_pending_changes_even_with_long_debounce()
    {
        using var temp = new TempDirectory();
        using (var service = new SettingsService(temp.SettingsPath, TimeSpan.FromMinutes(10)))
        {
            using var section = service.GetSection("app.demo", new TestSettings());
            section.SetValue("Count", 9);
            Assert.IsFalse(File.Exists(temp.SettingsPath));
            service.Flush();
            Assert.IsTrue(File.Exists(temp.SettingsPath));
            Assert.AreEqual(9, (int)Section(ReadDocument(temp.SettingsPath), "app.demo")["count"]!);

            section.SetValue("Count", 11);
            Assert.AreEqual(9, (int)Section(ReadDocument(temp.SettingsPath), "app.demo")["count"]!);
        }

        Assert.AreEqual(11, (int)Section(ReadDocument(temp.SettingsPath), "app.demo")["count"]!);
    }

    [TestMethod]
    public void Reset_removes_the_section_when_no_unknown_fields_remain()
    {
        using var temp = new TempDirectory();
        using var service = new SettingsService(temp.SettingsPath, TimeSpan.Zero);
        using (var section = service.GetSection("app.demo", new TestSettings()))
        {
            section.SetValue("Count", 8);
            service.Flush();
            Assert.IsTrue(ReadDocument(temp.SettingsPath)["sections"]!.AsObject().ContainsKey("app.demo"));

            section.Reset();
            service.Flush();
            Assert.IsFalse(ReadDocument(temp.SettingsPath)["sections"]!.AsObject().ContainsKey("app.demo"));
        }
    }

    [TestMethod]
    public void Update_runs_caller_callback_outside_the_service_lock()
    {
        using var temp = new TempDirectory();
        using var service = new SettingsService(temp.SettingsPath, TimeSpan.Zero);
        using var section = service.GetSection("app.demo", new TestSettings());

        section.Update(value =>
        {
            value.Name = "callback";
            // If Update held the service lock while invoking this callback, the background
            // SetValue would block and this wait would time out.
            var reentered = Task.Run(() => section.SetValue("Count", 5));
            Assert.IsTrue(reentered.Wait(TimeSpan.FromSeconds(5)));
        });

        Assert.AreEqual(5, section.Value.Count);
        Assert.AreEqual("callback", section.Value.Name);
    }
}
