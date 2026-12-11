using Skiff.Core.Lifecycle;
using Skiff.Core.Memory;
using Skiff.Core.Settings;

namespace Skiff.Core.Tests;

public class SettingsFormTests
{
    [Fact]
    public void ToFormData_Default_Shows_Documented_Values()
    {
        var form = SettingsForm.ToFormData(SkiffSettings.Default);

        Assert.Equal("00:05:00", form.LowAfter);
        Assert.Equal("00:30:00", form.FrozenAfter);
        Assert.Equal("02:00:00", form.DiscardAfter);
        Assert.Equal("00:01:00", form.AudioProtection);
        Assert.Equal("800", form.SoftMb);
        Assert.Equal("1200", form.HardMb);
        Assert.Equal("150", form.SlopeMb);
        Assert.Equal("00:10:00", form.SlopeWindow);
        Assert.Equal("00:10:00", form.MinRestartInterval);
        Assert.Equal(string.Empty, form.Whitelist);
        Assert.True(form.BlocklistEnabled);
        Assert.Equal(string.Empty, form.MseVideoBufferMb);
        Assert.Equal(string.Empty, form.MseAudioBufferMb);
        Assert.False(form.FollowSystemProxy);
        Assert.False(form.DoNotDisturb);
    }

    [Fact]
    public void TryBuild_Default_Form_Reproduces_Default_Settings()
    {
        var form = SettingsForm.ToFormData(SkiffSettings.Default);

        Assert.True(SettingsForm.TryBuild(form, out var built, out var errors), string.Join("; ", errors));
        Assert.Empty(errors);
        AssertSameContent(SkiffSettings.Default, built);
    }

    [Fact]
    public void ToFormData_Then_TryBuild_Preserves_Custom_Settings()
    {
        var original = new SkiffSettings(
            new LifecycleThresholds(
                TimeSpan.FromMinutes(7),
                TimeSpan.FromMinutes(31),
                TimeSpan.FromHours(3),
                TimeSpan.FromSeconds(90)),
            // Whole-MiB budgets: the form edits budgets in MiB, so a non-MiB
            // byte value is deliberately rounded down by ToFormData.
            new WatchdogConfig(
                700L * 1024 * 1024,
                1_100L * 1024 * 1024,
                99L * 1024 * 1024,
                TimeSpan.FromMinutes(4),
                TimeSpan.FromMinutes(5)),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "keep.example", "bilibili.com" },
            BlocklistEnabled: false,
            MseVideoBufferMb: 256,
            MseAudioBufferMb: 64,
            FollowSystemProxy: true,
            DoNotDisturb: true);

        var form = SettingsForm.ToFormData(original);
        Assert.True(SettingsForm.TryBuild(form, out var built, out var errors), string.Join("; ", errors));

        Assert.Equal(original.Lifecycle, built.Lifecycle);
        Assert.Equal(original.Watchdog, built.Watchdog);
        Assert.Equal(original.BlocklistEnabled, built.BlocklistEnabled);
        Assert.Equal(original.MseVideoBufferMb, built.MseVideoBufferMb);
        Assert.Equal(original.MseAudioBufferMb, built.MseAudioBufferMb);
        Assert.Equal(original.FollowSystemProxy, built.FollowSystemProxy);
        Assert.Equal(original.DoNotDisturb, built.DoNotDisturb);
        Assert.True(original.Whitelist.SetEquals(built.Whitelist));
    }

    [Fact]
    public void TryBuild_Blank_Mse_Fields_Mean_Official_Default_Null()
    {
        var form = SettingsForm.ToFormData(SkiffSettings.Default) with
        {
            MseVideoBufferMb = "  ",
            MseAudioBufferMb = string.Empty,
        };

        Assert.True(SettingsForm.TryBuild(form, out var built, out _));
        Assert.Null(built.MseVideoBufferMb);
        Assert.Null(built.MseAudioBufferMb);
    }

    [Theory]
    [InlineData("00:05:00", 5)]
    [InlineData("02:00:00", 120)]
    [InlineData("00:00:30", 0)]
    [InlineData("2:00:00", 120)]
    [InlineData("1.00:00:00", 1440)]
    [InlineData("1.02:03:04", 1563)]
    public void TryParseDuration_Accepts_Hh_Mm_Ss(string text, int expectedMinutes)
    {
        Assert.True(SettingsForm.TryParseDuration(text, out var value));
        Assert.Equal(expectedMinutes, (int)value.TotalMinutes);
    }

    [Fact]
    public void TryParseDuration_Rejects_Bare_Hours_At_Or_Above_24()
    {
        // .NET TimeSpan.TryParse reads "24:00:00" as 24 DAYS (the day:hh:mm:ss
        // form), so a 24-hour entry used to be stored 24× too large and could
        // never round-trip. Bare hh must stay < 24; a day-qualified value is the
        // explicit way to write 24h+.
        Assert.False(SettingsForm.TryParseDuration("24:00:00", out _));
        Assert.False(SettingsForm.TryParseDuration("30:00:00", out _));
    }

    [Fact]
    public void FormatDuration_Keeps_The_Day_Component()
    {
        // Previously hh\:mm\:ss dropped Days, so 24h displayed as 00:00:00 and the
        // next save rejected it.
        Assert.Equal("1.00:00:00", SettingsForm.FormatDuration(TimeSpan.FromHours(24)));
        Assert.Equal("1.06:00:00", SettingsForm.FormatDuration(TimeSpan.FromHours(30)));
        Assert.Equal("02:00:00", SettingsForm.FormatDuration(TimeSpan.FromHours(2)));
    }

    [Theory]
    [InlineData(0, 5, 0)] // 5 minutes
    [InlineData(2, 0, 0)] // 2 hours
    [InlineData(24, 0, 0)] // exactly 24 hours
    [InlineData(30, 0, 0)] // 30 hours
    [InlineData(26, 3, 4)] // 26h03m04s
    public void Duration_Format_Then_Parse_Roundtrips(int hours, int minutes, int seconds)
    {
        var original = new TimeSpan(hours, minutes, seconds);

        var text = SettingsForm.FormatDuration(original);

        Assert.True(SettingsForm.TryParseDuration(text, out var parsed));
        Assert.Equal(original, parsed);
    }

    [Fact]
    public void TryBuild_Roundtrips_A_Discard_Threshold_Above_24_Hours()
    {
        var original = new SkiffSettings(
            new LifecycleThresholds(
                TimeSpan.FromMinutes(5),
                TimeSpan.FromMinutes(30),
                TimeSpan.FromHours(30),
                TimeSpan.FromSeconds(60)),
            WatchdogConfig.Default,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            BlocklistEnabled: true,
            MseVideoBufferMb: null,
            MseAudioBufferMb: null,
            FollowSystemProxy: false);

        var form = SettingsForm.ToFormData(original);
        Assert.Equal("1.06:00:00", form.DiscardAfter);

        Assert.True(SettingsForm.TryBuild(form, out var built, out var errors), string.Join("; ", errors));
        Assert.Equal(TimeSpan.FromHours(30), built.Lifecycle.DiscardAfter);
        Assert.Equal(original.Lifecycle, built.Lifecycle);
    }

    [Fact]
    public void TryBuild_Rejects_A_Bare_24_Hour_Entry_Instead_Of_Storing_24_Days()
    {
        var form = SettingsForm.ToFormData(SkiffSettings.Default) with { DiscardAfter = "24:00:00" };

        Assert.False(SettingsForm.TryBuild(form, out _, out var errors));
        Assert.Contains(errors, error => error.Contains("Discard 阈值", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("5")]
    [InlineData("-00:05:00")]
    [InlineData(null)]
    public void TryParseDuration_Rejects_Blank_Garbage_And_Bare_Numbers(string? text)
    {
        // "5" must not be read as five DAYS (TimeSpan.TryParse would); a bare
        // number is never a threshold the user means to type.
        Assert.False(SettingsForm.TryParseDuration(text, out _));
    }

    [Theory]
    [InlineData("256", 256)]
    [InlineData(" 32 ", 32)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void TryParseOptionalMegabytes_Blank_Is_Default_And_Integer_Parses(string? text, int? expected)
    {
        Assert.True(SettingsForm.TryParseOptionalMegabytes(text, out var value));
        Assert.Equal(expected, value);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-8")]
    [InlineData("1.5")]
    [InlineData("abc")]
    public void TryParseOptionalMegabytes_Rejects_Non_Positive_And_Fractional(string text)
    {
        Assert.False(SettingsForm.TryParseOptionalMegabytes(text, out _));
    }

    [Fact]
    public void TryBuild_Rejects_Non_Positive_Duration_With_Message()
    {
        var form = SettingsForm.ToFormData(SkiffSettings.Default) with { LowAfter = "00:00:00" };

        Assert.False(SettingsForm.TryBuild(form, out _, out var errors));
        var error = Assert.Single(errors);
        Assert.Contains("Low 阈值", error);
        Assert.Contains("大于 0 的时间", error);
    }

    [Fact]
    public void TryBuild_Rejects_Soft_Budget_Not_Below_Hard()
    {
        var form = SettingsForm.ToFormData(SkiffSettings.Default) with
        {
            SoftMb = "1200",
            HardMb = "800",
        };

        Assert.False(SettingsForm.TryBuild(form, out _, out var errors));
        Assert.Contains(errors, error => error.Contains("软预算必须小于硬预算", StringComparison.Ordinal));
    }

    [Fact]
    public void TryBuild_Allows_Soft_Equal_To_Hard_Triggering_Ordering_Error()
    {
        var form = SettingsForm.ToFormData(SkiffSettings.Default) with
        {
            SoftMb = "800",
            HardMb = "800",
        };

        Assert.False(SettingsForm.TryBuild(form, out _, out var errors));
        Assert.Contains(errors, error => error.Contains("软预算必须小于硬预算", StringComparison.Ordinal));
    }

    [Fact]
    public void TryBuild_Rejects_Lifecycle_Threshold_Ordering()
    {
        var form = SettingsForm.ToFormData(SkiffSettings.Default) with
        {
            LowAfter = "02:00:00",
            FrozenAfter = "00:30:00",
        };

        Assert.False(SettingsForm.TryBuild(form, out _, out var errors));
        Assert.Contains(errors, error => error.Contains("Low < Frozen < Discard", StringComparison.Ordinal));
    }

    [Fact]
    public void TryBuild_Rejects_Invalid_Mse_Value()
    {
        var form = SettingsForm.ToFormData(SkiffSettings.Default) with { MseVideoBufferMb = "0" };

        Assert.False(SettingsForm.TryBuild(form, out _, out var errors));
        Assert.Contains(errors, error => error.Contains("MSE 视频缓冲上限", StringComparison.Ordinal));
    }

    [Fact]
    public void TryBuild_Collects_Every_Problem_At_Once()
    {
        var form = SettingsForm.ToFormData(SkiffSettings.Default) with
        {
            LowAfter = "abc",
            SoftMb = "0",
            SlopeWindow = "",
            MseAudioBufferMb = "-1",
        };

        Assert.False(SettingsForm.TryBuild(form, out _, out var errors));
        Assert.Equal(4, errors.Count);
    }

    [Fact]
    public void ParseWhitelist_Trims_Drops_Blanks_And_Dedupes_Case_Insensitively()
    {
        var hosts = SettingsForm.ParseWhitelist(" bilibili.com \r\n\r\nfoo.example\nBILIBILI.COM \n");

        Assert.Equal(2, hosts.Count);
        Assert.Contains("bilibili.com", hosts);
        Assert.Contains("foo.example", hosts);
    }

    [Fact]
    public void FormatWhitelist_Sorts_And_Reparses_To_The_Same_Set()
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "zeta.example", "alpha.example" };

        var text = SettingsForm.FormatWhitelist(hosts);

        Assert.Equal("alpha.example" + Environment.NewLine + "zeta.example", text);
        Assert.True(hosts.SetEquals(SettingsForm.ParseWhitelist(text)));
    }

    [Fact]
    public void FormatDuration_Always_Uses_Hh_Mm_Ss()
    {
        Assert.Equal("00:00:30", SettingsForm.FormatDuration(TimeSpan.FromSeconds(30)));
        Assert.Equal("02:00:00", SettingsForm.FormatDuration(TimeSpan.FromHours(2)));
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
        Assert.True(expected.Whitelist.SetEquals(actual.Whitelist));
    }
}
