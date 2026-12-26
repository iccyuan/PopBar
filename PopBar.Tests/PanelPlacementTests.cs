using PopBar.Sdk;
using PopBar.UI;
using static PopBar.Native.NativeMethods;

namespace PopBar.Tests;

public class PanelPlacementTests
{
    private static readonly RECT Work1080At150 = new() { Left = 0, Top = 0, Right = 1920, Bottom = 1040 };

    [Fact]
    public void Tight_space_below_picks_roomier_side_and_clamps_body_height_within_work_area()
    {
        // Selection near the bottom on a 1040px-tall work area at 150% DPI (~693 DIP):
        // below has ~140px, above has ~720px (< full 885px), so it grows up with body clamped to fit cleanly above.
        var avoid = new ScreenRect(200, 740, 800, 820);
        var plan = PanelWindow.PlanPlacement(
            Work1080At150, scale: 1.5, marginPx: 21,
            cardWidthPx: 738, initialCardHeightPx: 300, chromeHeightPx: 255,
            requestedMaxBodyHeightDip: 420, minBodyHeightDip: 60,
            anchorX: 500, anchorY: 800, avoid: avoid, bodyMarginLeftPx: 24);

        Assert.True(plan.GrowUp);
        Assert.True(plan.EffectiveMaxBodyHeightDip < 420);
        Assert.True(plan.EffectiveMaxBodyHeightDip >= 60);
        // Reserved window top never goes above work.Top - margin, and bottom stays above the selection.
        Assert.True(plan.WindowY >= Work1080At150.Top - 21);
        Assert.True(plan.CardBottom <= avoid.Top);
        // Up-front reserved height covers the entire available slot so no mid-stream window resize is needed.
        Assert.InRange(plan.ReserveRootMinHeightDip * 1.5, plan.CardBottom - Work1080At150.Top - 2, plan.CardBottom - Work1080At150.Top + 2);
    }

    [Fact]
    public void Middle_selection_on_short_screen_fits_below_without_overflowing_bottom()
    {
        // 720 DIP screen (1080px @ 1.5x); selection in the middle leaves ~480px below and ~480px above.
        // Neither side fits full 885px, but 480px >= comfort height: places below and caps body so it never bounces off bottom.
        var avoid = new ScreenRect(200, 490, 800, 540);
        var plan = PanelWindow.PlanPlacement(
            Work1080At150, scale: 1.5, marginPx: 21,
            cardWidthPx: 738, initialCardHeightPx: 300, chromeHeightPx: 255,
            requestedMaxBodyHeightDip: 420, minBodyHeightDip: 60,
            anchorX: 500, anchorY: 520, avoid: avoid, bodyMarginLeftPx: 24);

        Assert.False(plan.GrowUp);
        Assert.True(plan.EffectiveMaxBodyHeightDip < 420);
        int reservedBottom = plan.WindowY + 21 + (int)Math.Round(plan.ReserveRootMinHeightDip * 1.5);
        Assert.True(reservedBottom <= Work1080At150.Bottom + 1);
    }

    [Fact]
    public void Giant_selection_leaving_no_room_on_either_side_grows_down_from_safe_in_screen_origin()
    {
        // Selection spans almost the whole screen height: both above (100px) and below (100px) are below comfort height.
        // Falls back to growing downwards from a Y where the entire expanded panel already fits inside the work area.
        var avoid = new ScreenRect(200, 120, 800, 900);
        var plan = PanelWindow.PlanPlacement(
            Work1080At150, scale: 1.5, marginPx: 21,
            cardWidthPx: 738, initialCardHeightPx: 300, chromeHeightPx: 255,
            requestedMaxBodyHeightDip: 420, minBodyHeightDip: 60,
            anchorX: 500, anchorY: 880, avoid: avoid, bodyMarginLeftPx: 24);

        Assert.False(plan.GrowUp);
        int cardTop = plan.WindowY + 21;
        int cardBottom = cardTop + (int)Math.Round(plan.ReserveRootMinHeightDip * 1.5);
        Assert.True(cardTop >= Work1080At150.Top);
        Assert.True(cardBottom <= Work1080At150.Bottom + 1);
    }

    [Fact]
    public void Plenty_of_room_below_keeps_requested_max_body_height()
    {
        var tallWork = new RECT { Left = 0, Top = 0, Right = 2560, Bottom = 1400 };
        var avoid = new ScreenRect(200, 100, 800, 140);
        var plan = PanelWindow.PlanPlacement(
            tallWork, scale: 1.0, marginPx: 14,
            cardWidthPx: 492, initialCardHeightPx: 200, chromeHeightPx: 170,
            requestedMaxBodyHeightDip: 420, minBodyHeightDip: 60,
            anchorX: 400, anchorY: 130, avoid: avoid, bodyMarginLeftPx: 16);

        Assert.False(plan.GrowUp);
        Assert.Equal(420, plan.EffectiveMaxBodyHeightDip, precision: 3);
        Assert.True(plan.WindowY + 14 >= avoid.Bottom);
    }
}
