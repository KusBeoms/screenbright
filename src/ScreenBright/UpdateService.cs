using System.Windows;
using System.Windows.Threading;
using ScreenBright.Core;
using ScreenBright.Core.Update;
using Forms = System.Windows.Forms;

namespace ScreenBright;

/// <summary>
/// Checks GitHub for a newer release shortly after start and every few hours (<see cref="ScreenBrightSettings.AutoUpdate"/>),
/// and from the tray menu on demand. A newer release is downloaded, verified and installed once no brightness key was
/// pressed for a moment. Background checks stay silent unless they install something; manual checks report every outcome.
/// </summary>
internal sealed class UpdateService : IDisposable
{
    private const int FirstCheckMs = 30_000;
    private const int IntervalMs = 6 * 60 * 60 * 1000;
    private const int RestartIdleMs = 3000;

    private readonly ScreenBrightSettings _settings;
    private readonly TrayIcon _tray;
    private readonly Func<long> _msSinceKey;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(FirstCheckMs) };
    private bool _checking;

    /// <param name="msSinceKey">Milliseconds since a brightness key was last pressed.</param>
    public UpdateService(ScreenBrightSettings settings, TrayIcon tray, Func<long> msSinceKey)
    {
        _settings = settings;
        _tray = tray;
        _msSinceKey = msSinceKey;
        _timer.Tick += (_, _) =>
        {
            _timer.Interval = TimeSpan.FromMilliseconds(IntervalMs);
            if (_settings.AutoUpdate) _ = CheckAsync(manual: false);
        };
        _timer.Start();
    }

    public async Task CheckAsync(bool manual)
    {
        if (_checking) return;
        if (!Updater.IsPublishedBuild)
        {
            if (manual) _tray.Notify("개발 빌드는 업데이트하지 않습니다.", ms: 3000);
            return;
        }

        _checking = true;
        try
        {
            if (manual) _tray.Notify("업데이트를 확인하는 중입니다.");
            var found = await Updater.DownloadLatestAsync(_settings.UpdateRepository);
            if (found is not { } update)
            {
                if (manual) _tray.Notify("최신 버전입니다.", ms: 3000);
                return;
            }

            Log.Info($"update: v{update.Version.ToString(3)} downloaded");
            // Never restart while the user is adjusting brightness.
            while (_msSinceKey() < RestartIdleMs)
                await Task.Delay(1000);

            _tray.Notify($"v{update.Version.ToString(3)}로 업데이트하고 다시 시작합니다.", ms: 3000);
            Updater.ApplyAndRestart(update.Path);
            Log.Info($"update: installing v{update.Version.ToString(3)}");
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            Log.Error("update failed", ex);
            if (manual) _tray.Notify($"업데이트에 실패했습니다: {ex.Message}", Forms.ToolTipIcon.Warning, 4000);
        }
        finally { _checking = false; }
    }

    public void Dispose() => _timer.Stop();
}
