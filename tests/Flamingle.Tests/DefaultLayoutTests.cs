using Flamingle.Core.Persistence;
using Flamingle.Core.Settings;
using Flamingle.Core.Zones;

namespace Flamingle.Tests;

public sealed class DefaultLayoutTests
{
    private const string Left = @"\\.\DISPLAY1";
    private const string Right = @"\\.\DISPLAY2";

    [Fact]
    public void Monitors_without_a_pick_use_the_default()
    {
        var s = AppSettings.Default with { DefaultZoneLayout = "grid-2x2" };
        Assert.Equal("grid-2x2", s.LayoutIdFor(Left));
        Assert.True(s.FollowsDefaultLayout(Left));
    }

    [Fact]
    public void Out_of_the_box_the_default_is_the_built_in_one()
        => Assert.Equal(ZoneLayout.DefaultId, AppSettings.Default.LayoutIdFor(Left));

    [Fact]
    public void A_pick_for_one_monitor_overrides_the_default_only_there()
    {
        var s = (AppSettings.Default with { DefaultZoneLayout = "grid-2x2" }).WithLayout(Right, "columns-3");
        Assert.Equal("columns-3", s.LayoutIdFor(Right));
        Assert.False(s.FollowsDefaultLayout(Right));
        Assert.Equal("grid-2x2", s.LayoutIdFor(Left));
    }

    [Fact]
    public void Changing_the_default_leaves_a_monitors_own_pick_alone()
    {
        var s = AppSettings.Default.WithLayout(Right, "columns-3") with { DefaultZoneLayout = "grid-2x2" };
        Assert.Equal("columns-3", s.LayoutIdFor(Right));
        Assert.Equal("grid-2x2", s.LayoutIdFor(Left));
    }

    [Fact]
    public void Picking_the_same_layout_as_the_default_still_counts_as_a_pick()
    {
        var s = AppSettings.Default.WithLayout(Right, ZoneLayout.DefaultId) with { DefaultZoneLayout = "grid-2x2" };
        Assert.Equal(ZoneLayout.DefaultId, s.LayoutIdFor(Right));
    }

    [Fact]
    public void Use_the_default_forgets_the_pick()
    {
        var s = (AppSettings.Default with { DefaultZoneLayout = "grid-2x2" }).WithLayout(Right, "columns-3");
        var reset = s.WithDefaultLayoutFor(Right);
        Assert.True(reset.FollowsDefaultLayout(Right));
        Assert.Equal("grid-2x2", reset.LayoutIdFor(Right));
        Assert.False(s.FollowsDefaultLayout(Right));   // the original is untouched
    }

    [Fact]
    public void Clearing_every_pick_puts_all_monitors_on_the_default()
    {
        var s = (AppSettings.Default with { DefaultZoneLayout = "grid-2x2" })
            .WithLayout(Left, "columns-3")
            .WithLayout(Right, "columns-2");
        var cleared = s.WithoutMonitorLayouts();
        Assert.Empty(cleared.ZoneLayouts);
        Assert.Equal("grid-2x2", cleared.LayoutIdFor(Left));
        Assert.Equal("grid-2x2", cleared.LayoutIdFor(Right));
        Assert.Equal("grid-2x2", cleared.DefaultZoneLayout);   // the default itself is kept
        Assert.Equal(2, s.ZoneLayouts.Count);                  // the original is untouched
    }

    [Fact]
    public void Clearing_with_nothing_picked_changes_nothing()
        => Assert.Same(AppSettings.Default, AppSettings.Default.WithoutMonitorLayouts());

    [Fact]
    public void An_unknown_default_falls_back_to_the_built_in_one()
        => Assert.Equal(ZoneLayout.DefaultId, (AppSettings.Default with { DefaultZoneLayout = "nope" }).LayoutIdFor(Left));

    [Fact]
    public void The_default_survives_a_round_trip()
    {
        var path = Path.Combine(Path.GetTempPath(), "flamingle-tests-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var file = new JsonFile<AppSettings>(path);
            file.Save((AppSettings.Default with { DefaultZoneLayout = "grid-2x2" }).WithLayout(Right, "columns-3"));
            var loaded = file.Load(AppSettings.Default);
            Assert.Equal("grid-2x2", loaded.LayoutIdFor(Left));
            Assert.Equal("columns-3", loaded.LayoutIdFor(Right));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Settings_from_before_the_default_load_with_the_built_in_one()
    {
        var path = Path.Combine(Path.GetTempPath(), "flamingle-tests-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, """{ "ZoneLayouts": { "\\\\.\\DISPLAY2": "columns-3" } }""");
            var loaded = new JsonFile<AppSettings>(path).Load(AppSettings.Default);
            Assert.Equal(ZoneLayout.DefaultId, loaded.LayoutIdFor(Left));
            Assert.Equal("columns-3", loaded.LayoutIdFor(Right));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
