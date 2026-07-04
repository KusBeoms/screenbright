using System.Windows.Forms;

namespace ScreenBright;

internal static class Program
{
    private const string MutexName = "Local\\ScreenBright.SingleInstance";

    [STAThread]
    private static void Main()
    {
        using var mutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show(
                "ScreenBright가 이미 실행 중입니다. 트레이 아이콘을 확인하세요.",
                "ScreenBright",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        Application.SetHighDpiMode(HighDpiMode.SystemAware);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new TrayApplicationContext());

        GC.KeepAlive(mutex);
    }
}
