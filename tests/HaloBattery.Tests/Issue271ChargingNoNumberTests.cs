using System.Text.Json.Nodes;
using HaloBattery.Core.Abstractions;
using HaloBattery.Core.Localization;
using HaloBattery.Host.Surfaces;
using HaloBattery.Tray.Notifications;
using HaloBattery.Tray.Shell;
using SkiaSharp;

namespace HaloBattery.Tests;

// #271 follow-up (comment 8253730825, G502 LIGHTSPEED 046D:C08D): a device that reports no level while it charges
// (voltage-only Logitech, Glorious Model I 2, Waizowl, XIBERIA K03S, SAPJoy/GameSir pads) used to hold its pre-charge
// level as the row's level, so the tray icon and widget kept showing e.g. 20 % for an hour of charging. The readers now
// return that level in the text only (UiMessage "state.charging_was", UiParams level) with Level null: every drawing
// surface shows charging without a number, the tooltip still says "about N% before it was plugged in", and alerts treat
// the row as charging.
public sealed class Issue271ChargingNoNumberTests
{
    private const string Key = "logitech:C15E09CD";

    // The row LogitechProvider.ChargingWithoutLevel returns after a 20 % discharge reading (the reporter's case).
    private static readonly DeviceStatus Was = new(Key, "G502 LIGHTSPEED", null, true, Source: "logitech", Kind: "mouse",
        Approx: "charging (about 20% before it was plugged in)", UiMessage: "state.charging_was",
        UiParams: new Dictionary<string, object?> { ["level"] = 20 });

    // The same mouse charging with no earlier reading.
    private static readonly DeviceStatus Unknown = new(Key, "G502 LIGHTSPEED", null, true, Source: "logitech", Kind: "mouse",
        Approx: "charging (level not reported while charging)", UiMessage: "state.charging_level_unknown");

    [Fact]
    public void TheTooltipKeepsTheLevelBeforeChargingInAllTwelveLanguages()
    {
        var localizer = new Localizer();
        Assert.Equal(12, localizer.Languages.Count);
        var cache = new TrayTooltipCache();
        foreach (string language in localizer.Languages.Keys)
        {
            string state = localizer.DeviceState(Was, "", language);
            Assert.Contains("20", state, StringComparison.Ordinal);
            Assert.Equal(localizer.Translate("state.charging_was", language, parameters: new Dictionary<string, object?> { ["level"] = 20 }), state);
            Assert.NotEqual(localizer.DeviceState(Unknown, "", language), state);
            string tooltip = cache.Get(localizer, Was, "G502 LIGHTSPEED", "", language);
            Assert.Contains(state, tooltip, StringComparison.Ordinal);
        }
        Assert.Equal("charging (about 20% before it was plugged in)", localizer.DeviceState(Was));
        // The Devices page, the status file description and the Diagnostics device list all use the same text.
        Assert.Equal("G502 LIGHTSPEED: charging (about 20% before it was plugged in)", localizer.Describe(Was));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheTrayIconDrawsChargingWithNoNumberLikeAnUnknownLevel(bool percentInIcon)
    {
        var preferences = new TrayPreferences(new JsonObject { ["percent_in_icon"] = percentInIcon, ["hide_disconnected"] = true });
        var icon = preferences.RenderOptions(Was.WithPowerState(), 32, false, 0.25);
        Assert.Equal(((int?)null, true, true, false, 0.25), (icon.Level, icon.Charging, icon.Online, icon.Percentage, icon.AnimationPhase));
        Assert.Equal(preferences.RenderOptions(Unknown.WithPowerState(), 32, false, 0.25), icon);
        // A connected charging device: drawn, also with "Hide disconnected devices" on.
        Assert.False(TrayPreferences.Disconnected(Was));
        Assert.Equal([Key], TrayApplication.DrawnRows(preferences, new(), [Was], placeholder: null).Select(row => row.Key));
    }

    // Ink in the widget's caption band under the ring, drawn with the tray's own icon options, as TaskbarWidgetHost does.
    private static int Caption(DeviceStatus device)
    {
        var preferences = new TrayPreferences(new JsonObject());
        using var glyphs = new WidgetGlyphs();
        using var image = new SKBitmap(100, 60);
        using var canvas = new SKCanvas(image);
        canvas.Clear(SKColors.Transparent);
        var icon = new WidgetIcon(preferences.RenderOptions(device, 20, false, 0), default, false, ShowCaption: true);
        glyphs.DrawButton(canvas, device, 25, WidgetLayout.Measure(20, 120, 60), false, new(1), false, 20, icon, 0);
        canvas.Flush();
        int sum = 0;
        for (int row = 44; row < 55; row++)
        for (int col = 6; col < 44; col++) sum += image.GetPixel(col, row).Alpha;
        return sum;
    }

    [Fact]
    public void TheWidgetDrawsNoCaptionAndOneRingPicksAnotherDevice()
    {
        // The old shape (Level 20) drew "20" under the ring; the row now draws no caption.
        Assert.True(Caption(Was with { Level = 20 }) > 0);
        Assert.Equal(0, Caption(Was));
        // One Ring follows the lowest level among live rows: a charging mouse with no number no longer beats a 60 % keyboard.
        var keyboard = new DeviceStatus("keyboard", "Keyboard", 60, Kind: "keyboard");
        Assert.Equal([Key, "keyboard"], WidgetLayout.Order([Was with { Level = 20 }, keyboard], null).Select(d => d.Key));
        Assert.Equal(["keyboard", Key], WidgetLayout.Order([Was, keyboard], null).Select(d => d.Key));
    }

    // The charge-complete reading (0x1001 flags 80|01): 100 %, which the tray turns into Full.
    private static readonly DeviceStatus Complete = new DeviceStatus(Key, "G502 LIGHTSPEED", 100, true, Source: "logitech", Kind: "mouse").WithPowerState();

    private sealed class NoFullscreen : IUserNotificationState { public bool FullscreenAppRunning() => false; }

    [Fact]
    public void AlertsTreatTheRowAsChargingAndChargeCompleteStillAlertsFull()
    {
        var delivered = new List<BatteryNotification>();
        long now = 100_000;
        var manager = new BatteryNotificationManager(new NoFullscreen(), delivered.Add, milliseconds: () => now);
        var options = new NotificationOptions(Low: 20, Connected: true);
        var battery = new DeviceStatus(Key, "G502 LIGHTSPEED", 20, false, Source: "logitech", Kind: "mouse");
        manager.Process(battery, options);
        now += 2_000; manager.FlushHeld(options);
        Assert.Equal("low", Assert.Single(delivered).Kind);
        delivered.Clear();

        // Plugged in: a charging session starts (no number in the toast), no low alert, no Connected toast.
        foreach (int _ in new[] { 1, 2, 3 })
        {
            now += 60_000; manager.Process(Was, options); manager.FlushHeld(options);
        }
        var charging = Assert.Single(delivered);
        Assert.Equal(("charging", "G502 LIGHTSPEED", (int?)null), (charging.Kind, charging.Text, charging.Toast!.BatteryPercent));
        Assert.Equal(("ChargingStarted", (int?)null, true), (manager.VisibleState(Key, options)!.EventKind,
            manager.VisibleState(Key, options)!.BatteryPercent, manager.VisibleState(Key, options)!.IsCharging));
        delivered.Clear();

        // Charge complete (0x1001 80|01): 100 % and the Full alert, as before.
        now += 60_000; manager.Process(Complete, options);
        Assert.Equal("full", Assert.Single(delivered).Kind);
        delivered.Clear();
        // A top-up that reports charging without a level again after Full is no new session: no second Full alert.
        now += 60_000; manager.Process(Was, options);
        now += 60_000; manager.Process(Complete, options);
        Assert.Empty(delivered);
    }

    [Fact]
    public void TheLowSoundRearmsWhileTheDeviceChargesWithNoLevel()
    {
        var played = new List<string>();
        var sounds = new LowBatterySoundScheduler(played.Add);
        var battery = new DeviceStatus(Key, "G502 LIGHTSPEED", 15, false, Source: "logitech", Kind: "mouse");
        sounds.Process(battery, 20, true, 1000);
        sounds.Process(Was, 20, true, 1010);
        // Unplugged again a minute later, still low: the charger re-armed the sound, as a charging reading with a level does.
        sounds.Process(battery, 20, true, 1070);
        Assert.Equal(["low", "low"], played);
    }
}
