using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using MiniRockBot.Bridge.Mcp;

namespace MiniRockBot.Bridge.Tests;

/// <summary>A call refused with -32042: the user gets the link, the model is told to wait, the completion reaches the session.</summary>
[TestClass]
public sealed class McpUrlStepTests
{
    private const string HostToken = "host-token";

    private McpHarness _server = null!;
    private FakeHost _host = null!;
    private WebApplicationFactory<Program> _bridge = null!;
    private HttpClient _http = null!;
    private readonly string _data = TestData.NewDirectory();

    [TestInitialize]
    public async Task Init()
    {
        _server = new McpHarness();
        await _server.StartAsync();
        _host = new FakeHost();
        await _host.StartAsync();

        var config = new LiveConfig();
        config.Set("Bridge:DataDirectory", _data);
        config.Set("Bridge:HostUrl", _host.Url);
        config.Set("Bridge:Servers:notes:Url", _server.Url);
        config.Set("Bridge:Autonomy:notes:Server", "notes");
        config.Set("Bridge:Autonomy:notes:Tool", "*");
        _bridge = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Bridge:HostToken", HostToken);
            b.ConfigureAppConfiguration((_, c) => c.Add(config));
        });
        _http = _bridge.CreateClient();
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", HostToken);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!(await (await _http.PostAsJsonAsync("/mcp/search", new { query = "" })).Content.ReadFromJsonAsync<McpSearchResponse>())!
                   .Servers.Single().Connected)
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail("Timed out waiting for the server to connect.");
            await Task.Delay(100);
        }
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        _bridge.Dispose();
        await _server.DisposeAsync();
        await _host.DisposeAsync();
        TestData.Delete(_data);
    }

    private async Task<McpCallResponse> CallAsync(string tool)
    {
        using var response = await _http.PostAsJsonAsync("/mcp/call", new { server = "notes", tool, session = "s1" });
        return (await response.Content.ReadFromJsonAsync<McpCallResponse>())!;
    }

    [TestMethod]
    public async Task A_needed_browser_step_keeps_the_link_from_the_model_and_its_completion_reaches_the_session()
    {
        var refused = await CallAsync("private_notes");

        Assert.AreEqual("user-step-required", refused.Error);
        var text = string.Join("\n", refused.Content.Select(c => c.Text));
        StringAssert.Contains(text, "Sign in to the notes.");
        StringAssert.Contains(text, "call private_notes again");
        Assert.DoesNotContain("https://signin.example", text, "the link goes to the user only");

        await CallAsync("finish_signin");
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (_host.Events.Count == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        var finished = _host.Events.Single();
        Assert.AreEqual(("s1", "answer"), (finished.Session, finished.Kind));
        StringAssert.Contains(finished.Text, "Call private_notes again now.");

        var retried = await CallAsync("private_notes");
        Assert.IsFalse(retried.IsError);
        Assert.AreEqual("private note", retried.Content.Single().Text);
    }
}
