using RigControl.Desktop;
using RigControl.Hosting;
using Xunit;

namespace RigControl.Desktop.Tests;

public class MacTests
{
    [Fact]
    public void The_menu_bar_has_the_usual_shortcuts_and_none_twice()
    {
        var items = MacMenu.Build().SelectMany(g => g.Items).Where(i => i.Title is not null).ToList();
        foreach (var (key, action) in new[] { ("q", "terminate:"), ("w", "performClose:"), ("m", "performMiniaturize:"), ("c", "copy:"), ("v", "paste:") })
            Assert.Contains(items, i => i.Key == key && i.Keys == MacKeys.Command && i.Selector == action);
        Assert.Contains(items, i => i.Key == "," && i.Route == "settings");
        var keys = items.Where(i => i.Key.Length > 0).Select(i => (i.Key, i.Keys)).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
        Assert.All(items, i => Assert.Equal(1, new[] { i.Selector, i.Route, i.Link }.Count(x => x is not null)));
        Assert.All(items.Where(i => i.Route is not null and not "settings"), i =>
            Assert.True(ModuleCatalog.Find(i.Route == "games" ? "presence" : i.Route!)!.AvailableOn(RigControl.Core.Platform.HostPlatform.MacOS)));
    }

    [Fact]
    public void A_message_is_handed_over_only_on_RigControls_own_page()
    {
        var json = "{\"a\":\"it's \\\"x\\\" </script> \u2028 ü\"}";
        var script = MacPage.Script(json);
        const string guard = "if(window.location.protocol==='app:'&&window.location.host==='rigcontrol')window.__dispatchMessageCallback(";
        Assert.StartsWith(guard, script);
        Assert.Equal(json, System.Text.Json.JsonSerializer.Deserialize<string>(script[guard.Length..^2]));
        Assert.All(script, c => Assert.InRange(c, ' ', '~'));
        Assert.Equal("rigcontrol", UiSite.SchemeAddress(false).Host);
    }

    [Theory]
    [InlineData("Models (*.stl;*.3mf)|*.stl;*.3MF", "stl,3mf")]
    [InlineData("All files (*.*)|*.*", "")]
    [InlineData("nonsense", "")]
    [InlineData(null, "")]
    public void The_pages_file_filter_is_read(string? filter, string endings)
        => Assert.Equal(endings, string.Join(',', FileFilter.Parse(filter).Extensions));
}
