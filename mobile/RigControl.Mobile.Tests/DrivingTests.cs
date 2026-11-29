using RigControl.Mobile.Core.Driving;
using RigControl.Mobile.Core.Music;

namespace RigControl.Mobile.Tests;

public class SpeedTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    [Theory]
    [InlineData(26.8224, SpeedUnit.Mph, 60)]
    [InlineData(27.7778, SpeedUnit.Kmh, 100)]
    [InlineData(0, SpeedUnit.Mph, 0)]
    public void Metres_per_second_convert(double mps, SpeedUnit unit, double expected) =>
        Assert.Equal(expected, Speed.Convert(mps, unit), 1);

    [Theory]
    [InlineData("US", SpeedUnit.Mph)]
    [InlineData("gb", SpeedUnit.Mph)]
    [InlineData("DE", SpeedUnit.Kmh)]
    [InlineData(null, SpeedUnit.Kmh)]
    public void The_region_picks_the_unit(string? region, SpeedUnit unit) => Assert.Equal(unit, Speed.DefaultFor(region));

    [Fact]
    public void Readings_are_smoothed_and_glitches_skipped()
    {
        var s = new SpeedSmoother();
        Assert.Null(s.Current(T0));
        s.Add(20, 1, T0);
        Assert.Equal(20, s.Current(T0));
        s.Add(30, 1, T0.AddSeconds(1));               // blended: 20 + 0.4 * 10
        Assert.Equal(24, s.Current(T0.AddSeconds(1))!.Value, 3);
        s.Add(200, 1, T0.AddSeconds(2));              // a glitch: skipped
        s.Add(-1, 1, T0.AddSeconds(2));               // invalid: skipped
        s.Add(double.NaN, 1, T0.AddSeconds(2));
        s.Add(10, 30, T0.AddSeconds(2));              // too inaccurate: skipped
        Assert.Equal(24, s.Current(T0.AddSeconds(2))!.Value, 3);
    }

    [Fact]
    public void Crawling_is_standing_still_and_old_readings_expire()
    {
        var s = new SpeedSmoother();
        s.Add(0.6, -1, T0);
        Assert.Equal(0, s.Current(T0));
        Assert.Null(s.Current(T0 + SpeedSmoother.Stale + TimeSpan.FromSeconds(1)));
        s.Add(15, 1, T0.AddMinutes(5));               // a fresh start, not blended with the stale value
        Assert.Equal(15, s.Current(T0.AddMinutes(5)));
    }
}

public class CarMatcherTests
{
    private static readonly CarProfile Civic = new("a", "Honda Civic", "My Civic", "🚗");
    private static readonly CarProfile Truck = new("b", "F-150 CarPlay", "Work truck", "🛻");

    [Theory]
    [InlineData("HONDA  civic", "a")]
    [InlineData("F-150", "b")]
    [InlineData("F 150 Bluetooth", "b")]
    public void Reported_names_match_loosely(string route, string id) => Assert.Equal(id, CarMatcher.Match(route, [Civic, Truck], null)!.Id);

    [Fact]
    public void An_unknown_car_uses_the_hand_picked_one_or_none()
    {
        Assert.Equal("b", CarMatcher.Match("Rental Car", [Civic, Truck], "b")!.Id);
        Assert.Null(CarMatcher.Match("Rental Car", [Civic, Truck], null));
        Assert.Null(CarMatcher.Match("", [Civic, Truck], "missing"));
    }

    [Fact]
    public void A_new_profile_is_named_after_the_car_and_cut_short()
    {
        var p = CarProfile.New(new string('x', 80));
        Assert.Equal(CarProfile.MaxName, p.DisplayName.Length);
        Assert.Equal(p.DetectedName, p.DisplayName);
    }
}

public class DrivingCardTests
{
    private static readonly CarProfile Civic = new("a", "Honda Civic", "My Civic", "🚗");
    private static readonly PhoneMusicTrack Song = new("Made Up Song", "Some Band", "An Album", true, 10, 200);

    [Fact]
    public void Speed_is_hidden_unless_switched_on()
    {
        var hidden = DrivingCardText.Build(Civic, 26.8224, false, SpeedUnit.Mph, Song, "https://a/b.jpg", 1);
        Assert.Equal("🚗 My Civic", hidden.Details);
        Assert.True(hidden.Listening);
        Assert.Equal("Apple Music", hidden.Name);
        Assert.Equal("♪ Made Up Song — Some Band", hidden.State);
        Assert.Equal("https://a/b.jpg", hidden.ArtUrl);
        var shown = DrivingCardText.Build(Civic, 26.8224, true, SpeedUnit.Mph, Song, null, 1);
        Assert.Equal("🚗 My Civic · 60 mph", shown.Details);
        Assert.Equal("🚗 My Civic · 97 km/h", DrivingCardText.Build(Civic, 26.8224, true, SpeedUnit.Kmh, Song, null, 1).Details);
    }

    [Fact]
    public void No_song_no_car_no_speed_reading()
    {
        var c = DrivingCardText.Build(null, null, true, SpeedUnit.Mph, Song with { Playing = false }, "https://a/b.jpg", 1);
        Assert.Equal("Driving", c.Name);
        Assert.False(c.Listening);
        Assert.Equal("🚗 Driving", c.Details);
        Assert.Null(c.State);
        Assert.Null(c.ArtUrl); // no art without a song
    }

    [Fact]
    public void The_gate_sends_song_changes_soon_and_speed_every_15_seconds()
    {
        var t = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var gate = new DrivingCardGate();
        DrivingCard At(double mps, string title) => DrivingCardText.Build(Civic, mps, true, SpeedUnit.Mph, Song with { Title = title }, null, 1);
        Assert.True(gate.ShouldSend(At(20, "A"), t));
        Assert.False(gate.ShouldSend(At(20, "A"), t.AddSeconds(30)));    // nothing changed
        Assert.False(gate.ShouldSend(At(25, "A"), t.AddSeconds(5)));     // only the speed, before 15 s
        Assert.True(gate.ShouldSend(At(25, "A"), t.AddSeconds(15)));
        Assert.False(gate.ShouldSend(At(25, "B"), t.AddSeconds(17)));    // a new song, but within 4 s
        Assert.True(gate.ShouldSend(At(25, "B"), t.AddSeconds(19)));
    }
}

public class AlbumArtTests
{
    private sealed class Search(string json) : HttpMessageHandler
    {
        public int Asked;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked++;
            Assert.Equal("itunes.apple.com", request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task The_cover_comes_from_apples_image_servers_and_is_remembered()
    {
        var search = new Search("""{"results":[{"trackName":"Other Song","artistName":"Some Band","artworkUrl100":"https://is1-ssl.mzstatic.com/x/100x100bb.jpg"},{"trackName":"Made Up Song","artistName":"Some Band & Guest","artworkUrl100":"https://is1-ssl.mzstatic.com/y/100x100bb.jpg"}]}""");
        var art = new AlbumArtLookup(new HttpClient(search), new Clock());
        Assert.Equal("https://is1-ssl.mzstatic.com/y/512x512bb.jpg", await art.FindAsync("Made Up Song", "Some Band"));
        Assert.Equal("https://is1-ssl.mzstatic.com/y/512x512bb.jpg", await art.FindAsync("Made Up Song", "Some Band"));
        Assert.Equal(1, search.Asked);
    }

    [Fact]
    public async Task A_cover_elsewhere_is_never_used_and_questions_are_spaced_out()
    {
        var clock = new Clock();
        var search = new Search("""{"results":[{"trackName":"Made Up Song","artistName":"Some Band","artworkUrl100":"https://evil.example/100x100bb.jpg"}]}""");
        var art = new AlbumArtLookup(new HttpClient(search), clock);
        Assert.Null(await art.FindAsync("Made Up Song", "Some Band"));
        Assert.Null(await art.FindAsync("Another", "Some Band")); // within 10 s: not asked
        Assert.Equal(1, search.Asked);
        clock.Now = clock.Now.AddSeconds(11);
        Assert.Null(await art.FindAsync("Another", "Some Band"));
        Assert.Equal(2, search.Asked);
    }
}
