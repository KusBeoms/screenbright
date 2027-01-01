using System.Text.Json;
using System.Text.Json.Nodes;
using ScreenBright.Core;
using ScreenBright.Core.Ddc;

namespace ScreenBright.Mcp;

/// <summary>
/// Model Context Protocol server (JSON-RPC 2.0, one message per line on stdio) that lets an AI client read and set
/// monitor brightness, contrast and power over DDC/CI. Stateless: every call opens the monitors, acts and releases them.
/// </summary>
public sealed class McpServer(DdcMonitorController ddc, McpServer.Options options)
{
    public sealed record Options(bool AllowControl = true);

    public const string LatestProtocol = "2025-06-18";
    private static readonly string[] SupportedProtocols = [LatestProtocol, "2025-03-26", "2024-11-05"];

    /// <summary>Handles one JSON-RPC message. Returns null for notifications.</summary>
    public async Task<JsonObject?> HandleAsync(JsonObject msg, CancellationToken ct = default)
    {
        var id = msg["id"]?.DeepClone();
        var method = Str(msg["method"]);
        if (method is null) return id is null ? null : Error(id, -32600, "Invalid request: missing or non-string method");
        bool isNotification = id is null;

        try
        {
            JsonNode? result = method switch
            {
                "initialize" => Initialize(msg["params"] as JsonObject),
                "ping" => new JsonObject(),
                "tools/list" => new JsonObject { ["tools"] = ToolDefinitions() },
                "tools/call" => await Task.Run(() => CallTool(msg["params"] as JsonObject), ct),
                _ when method.StartsWith("notifications/") => null,
                _ => throw new RpcException(-32601, $"Method not found: {method}"),
            };
            if (isNotification) return null;
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result ?? new JsonObject() };
        }
        catch (RpcException ex)
        {
            return isNotification ? null : Error(id!, ex.Code, ex.Message);
        }
    }

    private static JsonObject Initialize(JsonObject? p)
    {
        var requested = Str(p?["protocolVersion"]);
        var version = requested is not null && SupportedProtocols.Contains(requested) ? requested : LatestProtocol;
        return new JsonObject
        {
            ["protocolVersion"] = version,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "screenbright",
                ["title"] = "ScreenBright",
                ["version"] = typeof(McpServer).Assembly.GetName().Version?.ToString(3) ?? "0.1.0",
            },
            ["instructions"] = "Controls the brightness, contrast and power of external monitors over DDC/CI. " +
                               "`list_monitors` shows them with their current values (monitor index 1 is the leftmost). " +
                               "`set_brightness` and `set_contrast` take percentages; `monitor_power` turns screens off or on.",
        };
    }

    private JsonArray ToolDefinitions()
    {
        var tools = new JsonArray
        {
            Tool("list_monitors", "List the external monitors that answer DDC/CI, left to right, with their current brightness and contrast (percent).",
                new JsonObject(), [], readOnly: true),
            Tool("read_log", "Read the end of ScreenBright's log file: key presses, standby/wake commands and what asked for them, monitor rescans, display changes, update checks and errors. Newest line last.",
                new JsonObject
                {
                    ["lines"] = Prop("integer", "How many of the newest lines to return (1-500, default 50)."),
                    ["filter"] = Prop("string", "Only lines containing this text (case-insensitive), e.g. \"standby\" or \"key down\"."),
                }, [], readOnly: true),
        };
        if (options.AllowControl)
        {
            // A JSON node can have only one parent, so each tool gets its own.
            static JsonObject Monitor() => Prop("integer", "Monitor index from list_monitors (1 = leftmost). Omit for all monitors.");
            tools.Add(Tool("set_brightness", "Set the brightness in percent (0-100) on one or all monitors.",
                new JsonObject { ["percent"] = Prop("integer", "0-100."), ["monitor"] = Monitor() }, ["percent"], readOnly: false));
            tools.Add(Tool("set_contrast", "Set the contrast in percent (0-100) of the monitor's own contrast range on one or all monitors. The tray app keeps contrast at its configured ceiling (default 70%) whenever a brightness hotkey is used.",
                new JsonObject { ["percent"] = Prop("integer", "0-100."), ["monitor"] = Monitor() }, ["percent"], readOnly: false));
            tools.Add(Tool("monitor_power", "Turn monitors off (DDC/CI standby) or back on. A screen that was turned off may need `on` to come back.",
                new JsonObject
                {
                    ["state"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("on", "standby"), ["description"] = "\"standby\" turns the screen off, \"on\" turns it on." },
                    ["monitor"] = Monitor(),
                }, ["state"], readOnly: false));
        }
        return tools;
    }

    private JsonObject CallTool(JsonObject? p)
    {
        var name = Str(p?["name"]) ?? throw new RpcException(-32602, "Missing or non-string tool name");
        var args = p!["arguments"] as JsonObject ?? new JsonObject();
        try
        {
            return name switch
            {
                "list_monitors" => ListMonitors(),
                "read_log" => ReadLog(args),
                "set_brightness" when options.AllowControl => SetLevel(args, "brightness"),
                "set_contrast" when options.AllowControl => SetLevel(args, "contrast"),
                "monitor_power" when options.AllowControl => Power(args),
                _ => throw new RpcException(-32602, $"Unknown tool: {name}"),
            };
        }
        catch (ToolException ex) { return ToolError(ex.Message); }
    }

    private static JsonObject ReadLog(JsonObject args)
    {
        int count = Math.Clamp(OptionalInt(args, "lines") ?? 50, 1, 500);
        var filter = args["filter"] is null ? null : RequiredString(args, "filter");
        var lines = Tail(Log.FilePath, count, filter);
        var items = new JsonArray(lines.Select(l => (JsonNode)l).ToArray());
        return ToolResult(new JsonObject { ["path"] = Log.FilePath, ["lines"] = items },
            lines.Count == 0 ? "(no matching log lines)" : string.Join('\n', lines));
    }

    /// <summary>The last <paramref name="count"/> lines (that contain <paramref name="filter"/>), oldest first. The app may be writing, so the file is opened shared.</summary>
    internal static IReadOnlyList<string> Tail(string path, int count, string? filter)
    {
        if (!File.Exists(path)) return [];
        var lines = new List<string>();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs);
        while (reader.ReadLine() is { } line)
            if (filter is null || line.Contains(filter, StringComparison.OrdinalIgnoreCase)) lines.Add(line);
        return lines.Count <= count ? lines : lines.GetRange(lines.Count - count, count);
    }

    private JsonObject ListMonitors()
    {
        var monitors = Open();
        try
        {
            var items = new JsonArray();
            var lines = new List<string> { "| # | Monitor | Brightness | Contrast |", "|---|---|---|---|" };
            for (int i = 0; i < monitors.Count; i++)
            {
                var m = monitors[i];
                int? brightness = ddc.TryGetBrightness(m.Handle, out var bMin, out var bCur, out var bMax) && bMax > bMin
                    ? Percent(bCur - bMin, bMax - bMin) : null;
                int? contrast = ddc.TryGetContrast(m.Handle, out var cCur, out var cMax) && cMax > 0 ? Percent(cCur, cMax) : null;
                items.Add(new JsonObject { ["index"] = i + 1, ["description"] = m.Description, ["brightness_percent"] = brightness, ["contrast_percent"] = contrast });
                lines.Add($"| {i + 1} | {m.Description} | {(brightness is { } b ? b + "%" : "?")} | {(contrast is { } c ? c + "%" : "?")} |");
            }
            return ToolResult(new JsonObject { ["monitors"] = items }, string.Join('\n', lines));
        }
        finally { ddc.ReleaseMonitors(monitors); }
    }

    private JsonObject SetLevel(JsonObject args, string what)
    {
        int percent = RequiredInt(args, "percent");
        if (percent is < 0 or > 100) throw new ToolException("'percent' must be between 0 and 100.");
        int? only = OptionalInt(args, "monitor");

        var monitors = Open();
        try
        {
            var applied = new JsonArray();
            foreach (var (m, index) in Select(monitors, only))
            {
                bool ok = what == "brightness"
                    ? ddc.TrySetBrightness(m.Handle, (uint)Math.Round(m.BrightnessMin + percent / 100.0 * (m.BrightnessMax - m.BrightnessMin)))
                    : ddc.TrySetContrast(m.Handle, (uint)Math.Round(percent / 100.0 * m.ContrastMax));
                applied.Add(new JsonObject { ["index"] = index, ["ok"] = ok });
            }
            return Result(applied, $"{what} {percent}%");
        }
        finally { ddc.ReleaseMonitors(monitors); }
    }

    private JsonObject Power(JsonObject args)
    {
        var state = RequiredString(args, "state");
        if (state is not ("on" or "standby")) throw new ToolException("'state' must be \"on\" or \"standby\".");
        int? only = OptionalInt(args, "monitor");

        var monitors = Open();
        try
        {
            var applied = new JsonArray();
            foreach (var (m, index) in Select(monitors, only))
            {
                bool ok = state == "on" ? ddc.TrySetMonitorOn(m.Handle) : ddc.TrySetMonitorStandby(m.Handle);
                applied.Add(new JsonObject { ["index"] = index, ["ok"] = ok });
            }
            return Result(applied, state == "on" ? "power on" : "standby");
        }
        finally { ddc.ReleaseMonitors(monitors); }
    }

    /// <summary>Monitors left to right, or a tool error when none answers.</summary>
    private List<DdcMonitorController.MonitorHandle> Open()
    {
        var monitors = ddc.GetPhysicalMonitors();
        if (monitors.Count == 0) throw new ToolException("No monitor answered DDC/CI. Check that DDC/CI is enabled in the monitor's own menu.");
        return monitors;
    }

    private static IEnumerable<(DdcMonitorController.MonitorHandle Monitor, int Index)> Select(List<DdcMonitorController.MonitorHandle> monitors, int? only)
    {
        if (only is { } n && (n < 1 || n > monitors.Count))
            throw new ToolException($"'monitor' must be between 1 and {monitors.Count}.");
        for (int i = 0; i < monitors.Count; i++)
            if (only is null || only == i + 1) yield return (monitors[i], i + 1);
    }

    private static JsonObject Result(JsonArray applied, string what)
    {
        var failed = applied.Count(a => a!["ok"]!.GetValue<bool>() == false);
        var text = failed == 0
            ? $"{what}: {applied.Count} monitor(s)"
            : $"{what}: {failed} of {applied.Count} monitor(s) did not accept the command";
        var structured = new JsonObject { ["results"] = applied };
        return failed == 0 ? ToolResult(structured, text) : ToolError(text);
    }

    private static int Percent(uint value, uint range) => (int)Math.Round(value * 100.0 / range);

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>A value of the wrong JSON type is a tool error, not a crash.</summary>
    private static int? OptionalInt(JsonObject args, string name)
    {
        var node = args[name];
        if (node is null) return null;
        if (node is JsonValue v && v.TryGetValue<int>(out var value)) return value;
        throw new ToolException($"'{name}' must be an integer.");
    }

    private static int RequiredInt(JsonObject args, string name) =>
        OptionalInt(args, name) ?? throw new ToolException($"'{name}' is required.");

    private static string RequiredString(JsonObject args, string name)
    {
        var node = args[name];
        if (node is not null && Str(node) is null) throw new ToolException($"'{name}' must be a string.");
        var v = Str(node);
        if (string.IsNullOrWhiteSpace(v)) throw new ToolException($"'{name}' is required.");
        return v;
    }

    private static JsonObject Tool(string name, string description, JsonObject props, string[] required, bool readOnly) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = props,
            ["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray()),
        },
        ["annotations"] = new JsonObject { ["readOnlyHint"] = readOnly, ["openWorldHint"] = false },
    };

    private static JsonObject Prop(string type, string description) => new() { ["type"] = type, ["description"] = description };

    private static JsonObject ToolResult(JsonObject structured, string text) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        ["structuredContent"] = structured,
        ["isError"] = false,
    };

    private static JsonObject ToolError(string message) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = message }),
        ["isError"] = true,
    };

    private static JsonObject Error(JsonNode id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };

    /// <summary>Keeps Korean and other non-ASCII text readable on the wire instead of escape sequences.</summary>
    public static readonly JsonSerializerOptions WireOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private sealed class RpcException(int code, string message) : Exception(message) { public int Code { get; } = code; }
    private sealed class ToolException(string message) : Exception(message);
}
