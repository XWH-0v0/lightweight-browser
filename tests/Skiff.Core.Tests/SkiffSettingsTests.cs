using Skiff.Core.Lifecycle;
using Skiff.Core.Memory;
using Skiff.Core.Settings;

namespace Skiff.Core.Tests;

public class SkiffSettingsTests
{
    [Fact]
    public void Default_Matches_Global_Constraints()
    {
        var d = SkiffSettings.Default;

        Assert.Equal(838_860_800, d.Watchdog.SoftBytes);
        Assert.Equal(1_258_291_200, d.Watchdog.HardBytes);
        Assert.Equal(157_286_400, d.Watchdog.SlopeBytes);
        Assert.Equal(TimeSpan.FromMinutes(10), d.Watchdog.SlopeWindow);
        Assert.Equal(TimeSpan.FromMinutes(10), d.Watchdog.MinRestartInterval);

        Assert.Equal(TimeSpan.FromMinutes(5), d.Lifecycle.LowAfter);
        Assert.Equal(TimeSpan.FromMinutes(30), d.Lifecycle.FrozenAfter);
        Assert.Equal(TimeSpan.FromHours(2), d.Lifecycle.DiscardAfter);
        Assert.Equal(TimeSpan.FromSeconds(60), d.Lifecycle.AudioProtection);

        Assert.Empty(d.Whitelist);
        Assert.True(d.BlocklistEnabled);
        Assert.Null(d.MseVideoBufferMb);
        Assert.Null(d.MseAudioBufferMb);
        Assert.False(d.FollowSystemProxy);
        Assert.False(d.DoNotDisturb);
    }

    [Fact]
    public void Default_Is_Not_Shared_Mutable_State()
    {
        // A singleton Default carrying a mutable HashSet would leak mutations
        // into every later caller; each access must produce fresh content.
        var first = SkiffSettings.Default;
        first.Whitelist.Add("leak.example");

        Assert.Empty(SkiffSettings.Default.Whitelist);
    }

    [Fact]
    public void Save_Then_Load_Preserves_Content()
    {
        var path = TempFilePath();
        try
        {
            var original = new SkiffSettings(
                new LifecycleThresholds(
                    TimeSpan.FromMinutes(7),
                    TimeSpan.FromMinutes(31),
                    TimeSpan.FromHours(3),
                    TimeSpan.FromSeconds(90)),
                new WatchdogConfig(
                    700_000_000,
                    1_100_000_000,
                    99_000_000,
                    TimeSpan.FromMinutes(4),
                    TimeSpan.FromMinutes(5)),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "keep.example", "bilibili.com" },
                BlocklistEnabled: false,
                MseVideoBufferMb: 256,
                MseAudioBufferMb: 64,
                FollowSystemProxy: true,
                DoNotDisturb: true);

            original.Save(path);
            Assert.True(File.Exists(path));

            var loaded = SkiffSettings.Load(path);

            // R5: record equality over HashSet<string> is reference-based, so the
            // roundtrip is proven field by field plus a set-aware whitelist check.
            Assert.Equal(original.Lifecycle, loaded.Lifecycle);
            Assert.Equal(original.Watchdog, loaded.Watchdog);
            Assert.Equal(original.BlocklistEnabled, loaded.BlocklistEnabled);
            Assert.Equal(original.MseVideoBufferMb, loaded.MseVideoBufferMb);
            Assert.Equal(original.MseAudioBufferMb, loaded.MseAudioBufferMb);
            Assert.Equal(original.FollowSystemProxy, loaded.FollowSystemProxy);
            Assert.Equal(original.DoNotDisturb, loaded.DoNotDisturb);
            Assert.Equal(original.Whitelist.Count, loaded.Whitelist.Count);
            Assert.True(original.Whitelist.SetEquals(loaded.Whitelist));
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Fact]
    public void Save_Then_Load_Default_Roundtrips()
    {
        var path = TempFilePath();
        try
        {
            SkiffSettings.Default.Save(path);
            var loaded = SkiffSettings.Load(path);

            AssertSameContent(SkiffSettings.Default, loaded);
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Fact]
    public void Save_Writes_TimeSpan_As_Readable_String()
    {
        var path = TempFilePath();
        try
        {
            SkiffSettings.Default.Save(path);
            var json = File.ReadAllText(path);

            // TimeSpan must travel as an ISO-ish string, not an opaque tick count.
            Assert.Contains("00:05:00", json);
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Fact]
    public void Load_Missing_File_Returns_Default()
    {
        var path = TempFilePath();

        AssertSameContent(SkiffSettings.Default, SkiffSettings.Load(path));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{")]
    [InlineData("{\"blocklistEnabled\":\"yes\"}")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("")]
    public void Load_Corrupt_Or_Empty_Json_Returns_Default(string json)
    {
        var path = WriteTempFile(json);
        try
        {
            AssertSameContent(SkiffSettings.Default, SkiffSettings.Load(path));
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Fact]
    public void Load_Is_Case_Insensitive_And_Ignores_Unknown_Members()
    {
        var path = WriteTempFile(
            """
            {
              "blocklistEnabled": false,
              "whitelist": ["Example.COM"],
              "lifecycle": {
                "lowAfter": "00:07:00",
                "frozenAfter": "00:31:00",
                "discardAfter": "03:00:00",
                "audioProtection": "00:01:30"
              },
              "followSystemProxy": true,
              "futureKnob": { "nested": true }
            }
            """);
        try
        {
            var loaded = SkiffSettings.Load(path);

            Assert.Equal(TimeSpan.FromMinutes(7), loaded.Lifecycle.LowAfter);
            Assert.Equal(TimeSpan.FromMinutes(31), loaded.Lifecycle.FrozenAfter);
            Assert.Equal(TimeSpan.FromHours(3), loaded.Lifecycle.DiscardAfter);
            Assert.Equal(TimeSpan.FromSeconds(90), loaded.Lifecycle.AudioProtection);

            // Missing members fall back to their defaults instead of zero values.
            Assert.Equal(WatchdogConfig.Default, loaded.Watchdog);
            Assert.False(loaded.BlocklistEnabled);
            Assert.True(loaded.FollowSystemProxy);
            Assert.Null(loaded.MseVideoBufferMb);
            Assert.Null(loaded.MseAudioBufferMb);
            Assert.Single(loaded.Whitelist);
            Assert.Contains("Example.COM", loaded.Whitelist);
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Fact]
    public void Load_Explicit_Null_Members_Falls_Back_To_Defaults()
    {
        var path = WriteTempFile(
            """
            {
              "lifecycle": null,
              "watchdog": null,
              "whitelist": null,
              "blocklistEnabled": null
            }
            """);
        try
        {
            var loaded = SkiffSettings.Load(path);

            AssertSameContent(SkiffSettings.Default, loaded);
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Fact]
    public void Load_Partial_Lifecycle_Object_Normalizes_Missing_Members_To_Defaults()
    {
        // M3: a hand-edited file that only tweaks lowAfter leaves every other
        // TimeSpan at the deserializer's zero value; zero would demote every tab
        // immediately, so each missing member falls back to its own default.
        var path = WriteTempFile(
            """
            {
              "lifecycle": {
                "lowAfter": "00:07:00"
              }
            }
            """);
        try
        {
            var loaded = SkiffSettings.Load(path);

            Assert.Equal(TimeSpan.FromMinutes(7), loaded.Lifecycle.LowAfter);
            Assert.Equal(LifecycleThresholds.Default.FrozenAfter, loaded.Lifecycle.FrozenAfter);
            Assert.Equal(LifecycleThresholds.Default.DiscardAfter, loaded.Lifecycle.DiscardAfter);
            Assert.Equal(LifecycleThresholds.Default.AudioProtection, loaded.Lifecycle.AudioProtection);
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Fact]
    public void Load_Zero_Or_Negative_Thresholds_And_Zero_Budgets_Normalize_To_Defaults()
    {
        var path = WriteTempFile(
            """
            {
              "lifecycle": {
                "lowAfter": "00:00:00",
                "frozenAfter": "-00:00:01",
                "discardAfter": "00:00:00",
                "audioProtection": "00:00:00"
              },
              "watchdog": {
                "softBytes": 0,
                "hardBytes": -1,
                "slopeBytes": 0,
                "slopeWindow": "00:00:00",
                "minRestartInterval": "-00:00:01"
              }
            }
            """);
        try
        {
            var loaded = SkiffSettings.Load(path);

            Assert.Equal(LifecycleThresholds.Default, loaded.Lifecycle);
            Assert.Equal(WatchdogConfig.Default, loaded.Watchdog);
        }
        finally
        {
            TryDelete(path);
        }
    }

    [Fact]
    public void Save_Leaves_No_Temp_File_Behind()
    {
        // M8: Save writes through AtomicFile (temp + replace); the sibling temp
        // must not survive a successful save.
        var path = TempFilePath();
        try
        {
            SkiffSettings.Default.Save(path);

            Assert.True(File.Exists(path));
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            TryDelete(path);
            TryDelete(path + ".tmp");
        }
    }

    private static void AssertSameContent(SkiffSettings expected, SkiffSettings actual)
    {
        Assert.Equal(expected.Lifecycle, actual.Lifecycle);
        Assert.Equal(expected.Watchdog, actual.Watchdog);
        Assert.Equal(expected.BlocklistEnabled, actual.BlocklistEnabled);
        Assert.Equal(expected.MseVideoBufferMb, actual.MseVideoBufferMb);
        Assert.Equal(expected.MseAudioBufferMb, actual.MseAudioBufferMb);
        Assert.Equal(expected.FollowSystemProxy, actual.FollowSystemProxy);
        Assert.Equal(expected.DoNotDisturb, actual.DoNotDisturb);
        Assert.Equal(expected.Whitelist.Count, actual.Whitelist.Count);
        Assert.True(expected.Whitelist.SetEquals(actual.Whitelist));
    }

    private static string WriteTempFile(string content)
    {
        var path = TempFilePath();
        File.WriteAllText(path, content);
        return path;
    }

    private static string TempFilePath()
    {
        // AppContext.BaseDirectory is always writable for the test host; the OS
        // temp directory can be redirected or locked down on some machines.
        var dir = Path.Combine(AppContext.BaseDirectory, "test-tmp");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, Guid.NewGuid().ToString("N") + ".json");
    }

    private static void TryDelete(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
