using System.Net;
using TarkovConnector.Core;

namespace TarkovConnector.Tests;

public sealed class DataTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("tc-tests").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static RawGameData Raw(string allowedCurrencies) => new(
        TestData.Utf8("""
        {"data":{"items":{
          "569668774bdc2da2298b4568":{"id":"569668774bdc2da2298b4568","name":"e","shortName":"e","basePrice":127},
          "g":{"id":"g","name":"g Name","shortName":"g Short","width":2,"height":1,"basePrice":19137,"types":["mods"],"lastLowPrice":205,"avg24hPrice":300,
               "sellToTrader":[{"trader":"t1","price":10,"priceRUB":1270,"currency":"EUR"}]}},
         "fleaMarket":{"enabled":true,"minPlayerLevel":1,"sellOfferFeeRate":0.07,"sellRequirementFeeRate":0.07,"allowedCurrencies":ALLOWED}}}
        """.Replace("ALLOWED", allowedCurrencies)),
        TestData.Utf8("""{"data":{"g Name":"Laser","g Short":"PEQ"}}"""),
        TestData.Utf8("""
        {"data":{"tasks":{"k":{"id":"k","name":"k name","trader":"t1","traderRequirements":[{"requirementType":"level","compareMethod":">=","value":2,"trader":"t1"}],"otherRequirements":[{"type":"dialogue"}],"objectives":[
          {"id":"o","type":"mark","description":"o","markerItem":"g"},{"id":"p","type":"taskStatus","description":"p","count":null}]}}}}
        """),
        TestData.Utf8("""{"data":{"k name":"Debut","o":"Mark it"}}"""),
        TestData.Utf8("""{"data":{"h":{"id":"h","name":"hn","normalizedName":"stash","levels":[{"level":1,"itemRequirements":[{"id":"r","item":"g","count":2,"attributes":{"foundInRaid":true}}]}]}}}"""),
        TestData.Utf8("""{"data":{"hn":"Stash"}}"""),
        TestData.Utf8("""{"data":{"t1":{"id":"t1","name":"tn"}}}"""), TestData.Utf8("""{"data":{"tn":"Peacekeeper"}}"""));

    [Fact]
    public void Euro_only_flea_prices_become_roubles()
    {
        var c = CatalogParser.Parse(Raw("""["EUR"]"""));
        Assert.Equal(205 * 127, c.Items["g"].FleaPrice);
        Assert.Equal(205, CatalogParser.Parse(Raw("[]")).Items["g"].FleaPrice);
    }

    [Fact]
    public void Names_and_optional_fields_parse()
    {
        var c = CatalogParser.Parse(Raw("[]"));
        Assert.Equal("Laser", c.Search("las").Single().Name);
        Assert.Equal("Peacekeeper", c.Items["g"].SellToTraders.Single().TraderName);
        Assert.Equal(["g"], c.Tasks["k"].Objectives[0].ItemIds);
        Assert.Equal("Mark it", c.Tasks["k"].Objectives[0].Description);
        Assert.Equal([new TraderLevelRequirement("t1", 2)], c.Tasks["k"].TraderLevels);
        Assert.True(c.Tasks["k"].HasUnverifiedGate);
        Assert.True(c.Stations["h"].Levels[0].Items[0].FoundInRaid);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> f) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => Task.FromResult(f(r));
    }

    [Fact]
    public async Task Client_revalidates_and_falls_back_to_cache()
    {
        TarkovDevClient Client(Func<HttpRequestMessage, HttpResponseMessage> f) => new(new HttpClient(new Handler(f)), _dir);
        var first = await Client(_ => new(HttpStatusCode.OK) { Content = new StringContent("{}"), Headers = { ETag = new("\"v1\"", true) } }).FetchAsync(GameMode.Seasonal);
        Assert.True(first.Changed);
        var second = await Client(r => new(r.Headers.IfNoneMatch.ToString() == "W/\"v1\"" ? HttpStatusCode.NotModified : HttpStatusCode.BadRequest)).FetchAsync(GameMode.Seasonal);
        Assert.Equal((false, false), (second.Changed, second.Offline));
        var offline = await Client(_ => throw new HttpRequestException("down")).FetchAsync(GameMode.Seasonal);
        Assert.True(offline.Offline);
        await Assert.ThrowsAsync<HttpRequestException>(() => Client(_ => throw new HttpRequestException("down")).FetchAsync(GameMode.Pve));
    }

    [Fact]
    public async Task Player_state_round_trips_per_mode()
    {
        var store = new PlayerStateStore(_dir);
        Assert.False(store.Load(GameMode.Seasonal).FleaOpen);
        Assert.True(store.Load(GameMode.Pvp).FleaOpen);
        await store.SaveAsync(GameMode.Seasonal, new PlayerState { Level = 7, CompletedTasks = ["a"], Stash = { ["x"] = new(1, 2) } });
        var p = store.Load(GameMode.Seasonal);
        Assert.Equal((7, new StashCount(1, 2)), (p.Level, p.Stash["x"]));
        Assert.Contains("a", p.CompletedTasks);
        Assert.Equal(1, store.Load(GameMode.Pvp).Level);
    }
}
