using System.Windows.Threading;
using OpenCvSharp;

namespace ScreenBright;

/// <summary>
/// Periodically grabs a frame from the default webcam and reports normalized ambient
/// brightness (0.0 = dark, 1.0 = bright). The camera device is only opened while running,
/// so it doesn't hold the webcam when auto mode is off.
/// </summary>
internal sealed class CameraBrightnessSensor : IDisposable
{
    private const int SampleIntervalMs = 2000;

    private readonly DispatcherTimer _timer;
    private VideoCapture? _capture;
    private bool _running;

    public event Action<double>? BrightnessSampled;
    public event Action? CameraUnavailable;

    public CameraBrightnessSensor()
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(SampleIntervalMs) };
        _timer.Tick += (_, _) => SampleOnce();
    }

    public void Start()
    {
        if (_running)
            return;

        _running = true;

        if (!TryOpenCamera())
        {
            _running = false;
            CameraUnavailable?.Invoke();
            return;
        }

        SampleOnce();
        _timer.Start();
    }

    public void Stop()
    {
        _running = false;
        _timer.Stop();
        _capture?.Release();
        _capture?.Dispose();
        _capture = null;
    }

    private bool TryOpenCamera()
    {
        try
        {
            _capture = new VideoCapture(0);
            return _capture.IsOpened();
        }
        catch
        {
            _capture?.Dispose();
            _capture = null;
            return false;
        }
    }

    private void SampleOnce()
    {
        if (!_running || _capture is null)
            return;

        try
        {
            using var frame = new Mat();
            if (!_capture.Read(frame) || frame.Empty())
            {
                CameraUnavailable?.Invoke();
                return;
            }

            using var gray = new Mat();
            Cv2.CvtColor(frame, gray, ColorConversionCodes.BGR2GRAY);
            double meanBrightness = Cv2.Mean(gray).Val0; // 0..255

            BrightnessSampled?.Invoke(Math.Clamp(meanBrightness / 255.0, 0.0, 1.0));
        }
        catch
        {
            CameraUnavailable?.Invoke();
        }
    }

    public void Dispose()
    {
        Stop();
    }
}
