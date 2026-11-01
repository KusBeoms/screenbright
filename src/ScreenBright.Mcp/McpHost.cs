using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ScreenBright.Core;
using ScreenBright.Core.Ddc;

namespace ScreenBright.Mcp;

/// <summary>
/// Runs the MCP stdio server: <c>ScreenBright.exe --mcp</c>.
/// Flag: --read-only (no set_brightness / set_contrast / monitor_power tools).
/// </summary>
public static class McpHost
{
    public static async Task<int> RunAsync(string[] args)
    {
        var server = new McpServer(new DdcMonitorController(), new McpServer.Options(AllowControl: !args.Contains("--read-only")));

        var utf8 = new UTF8Encoding(false);
        using var stdin = new StreamReader(Console.OpenStandardInput(), utf8);
        using var stdout = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true, NewLine = "\n" };
        var writeLock = new SemaphoreSlim(1, 1);
        Log.Info("mcp server started");

        var pending = new List<Task>();
        while (await stdin.ReadLineAsync() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonNode? node;
            try { node = JsonNode.Parse(line); }
            catch (JsonException)
            {
                await Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = null, ["error"] = new JsonObject { ["code"] = -32700, ["message"] = "Parse error" } });
                continue;
            }
            // Requests run concurrently so a slow DDC/CI call does not block ping or other calls.
            if (node is JsonObject obj) pending.Add(Handle(obj));
            else if (node is JsonArray batch) foreach (var m in batch.OfType<JsonObject>()) pending.Add(Handle(m.DeepClone().AsObject()));
            pending.RemoveAll(t => t.IsCompleted);
        }
        await Task.WhenAll(pending);
        return 0;

        async Task Handle(JsonObject msg)
        {
            try
            {
                var response = await server.HandleAsync(msg);
                if (response is not null) await Write(response);
            }
            catch (Exception ex)
            {
                Log.Error("mcp request failed", ex);
                if (msg["id"] is { } id)
                    await Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["error"] = new JsonObject { ["code"] = -32603, ["message"] = ex.Message } });
            }
        }

        async Task Write(JsonObject response)
        {
            await writeLock.WaitAsync();
            try { await stdout.WriteLineAsync(response.ToJsonString(McpServer.WireOptions)); }
            finally { writeLock.Release(); }
        }
    }
}
