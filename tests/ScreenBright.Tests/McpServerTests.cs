using System.Text.Json.Nodes;
using ScreenBright.Core.Ddc;
using ScreenBright.Mcp;

namespace ScreenBright.Tests;

/// <summary>Protocol and argument checks only: every case here is decided before any monitor is touched.</summary>
public class McpServerTests
{
    private static McpServer Server(bool allowControl = true) => new(new DdcMonitorController(), new McpServer.Options(allowControl));

    private static async Task<JsonObject> Call(McpServer server, string method, JsonObject? p = null, int id = 1)
    {
        var msg = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (p is not null) msg["params"] = p;
        return (await server.HandleAsync(msg))!;
    }

    private static JsonObject ToolCall(string name, JsonObject args) => new() { ["name"] = name, ["arguments"] = args };

    private static string[] ToolNames(JsonObject response) =>
        response["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToArray();

    [Fact]
    public async Task Initialize_negotiates_a_supported_protocol_and_falls_back_to_the_latest()
    {
        var r = await Call(Server(), "initialize", new JsonObject { ["protocolVersion"] = "2024-11-05" });
        Assert.Equal("2024-11-05", r["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.Equal("screenbright", r["result"]!["serverInfo"]!["name"]!.GetValue<string>());

        r = await Call(Server(), "initialize", new JsonObject { ["protocolVersion"] = "1999-01-01" });
        Assert.Equal(McpServer.LatestProtocol, r["result"]!["protocolVersion"]!.GetValue<string>());
    }

    [Fact]
    public async Task Read_only_mode_lists_only_the_read_tools()
    {
        Assert.Equal(["list_monitors", "read_log"], ToolNames(await Call(Server(allowControl: false), "tools/list")));
        Assert.Equal(["list_monitors", "read_log", "set_brightness", "set_contrast", "monitor_power"], ToolNames(await Call(Server(), "tools/list")));
    }

    [Fact]
    public async Task Control_tools_are_unknown_in_read_only_mode()
    {
        var r = await Call(Server(allowControl: false), "tools/call", ToolCall("set_brightness", new JsonObject { ["percent"] = 10 }));
        Assert.Equal(-32602, r["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task Notifications_get_no_response_and_unknown_methods_are_errors()
    {
        Assert.Null(await Server().HandleAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }));
        var r = await Call(Server(), "nope");
        Assert.Equal(-32601, r["error"]!["code"]!.GetValue<int>());
        Assert.NotNull((await Call(Server(), "ping"))["result"]);
    }

    [Theory]
    [InlineData("""{ "percent": 101 }""")]
    [InlineData("""{ "percent": -1 }""")]
    [InlineData("""{ "percent": "50" }""")]
    [InlineData("""{ }""")]
    [InlineData("""{ "percent": 50, "monitor": "left" }""")]
    public async Task Bad_brightness_arguments_are_tool_errors_not_crashes(string args)
    {
        var r = await Call(Server(), "tools/call", ToolCall("set_brightness", JsonNode.Parse(args)!.AsObject()));
        Assert.True(r["result"]!["isError"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Power_state_must_be_on_or_standby()
    {
        var r = await Call(Server(), "tools/call", ToolCall("monitor_power", new JsonObject { ["state"] = "off" }));
        Assert.True(r["result"]!["isError"]!.GetValue<bool>());
    }

    [Fact]
    public void Log_tail_returns_the_newest_matching_lines_oldest_first_and_tolerates_a_missing_file()
    {
        var path = Path.Combine(Path.GetTempPath(), "ScreenBrightLog-" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            Assert.Empty(McpServer.Tail(path, 5, null));

            File.WriteAllLines(path, ["a standby", "b key down", "c standby", "d wake", "e standby"]);
            Assert.Equal(["d wake", "e standby"], McpServer.Tail(path, 2, null));
            Assert.Equal(["c standby", "e standby"], McpServer.Tail(path, 5, "STANDBY").Skip(1));
            Assert.Equal(3, McpServer.Tail(path, 10, "standby").Count);
            Assert.Empty(McpServer.Tail(path, 10, "nothing"));

            // The app keeps the log open for appending while it is read.
            using var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            Assert.Equal(5, McpServer.Tail(path, 10, null).Count);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Bad_log_arguments_are_tool_errors()
    {
        var r = await Call(Server(), "tools/call", ToolCall("read_log", new JsonObject { ["lines"] = "ten" }));
        Assert.True(r["result"]!["isError"]!.GetValue<bool>());
    }
}
