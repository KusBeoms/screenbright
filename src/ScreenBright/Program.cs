using ScreenBright.Mcp;

namespace ScreenBright;

/// <summary>One exe, two modes: the tray app (default) and the MCP stdio server (--mcp).</summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // MCP clients start us with redirected stdin/stdout; a GUI-subsystem exe still inherits those handles.
        if (args.Contains("--mcp")) return McpHost.RunAsync(args).GetAwaiter().GetResult();

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
