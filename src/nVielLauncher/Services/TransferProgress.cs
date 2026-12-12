using System.Diagnostics;

namespace nVielLauncher.Services;

/// <summary>
/// Thread-safe snapshot of a single download. The download loop writes bytes here,
/// the update window polls it to show progress, speed and the remaining time.
/// </summary>
public sealed class TransferProgress
{
    private readonly object _sync = new();
    private long _received;
    private long _total;
    private double _speed;
    private long _lastTimestamp;
    private long _lastReceived;

    public long Received
    {
        get { lock (_sync) return _received; }
    }

    public long Total
    {
        get { lock (_sync) return _total; }
    }

    /// <summary>Smoothed speed in bytes per second (0 until the first sample).</summary>
    public double BytesPerSecond
    {
        get { lock (_sync) return _speed; }
    }

    public bool IsComplete
    {
        get { lock (_sync) return _total > 0 && _received >= _total; }
    }

    public double Fraction
    {
        get
        {
            lock (_sync)
                return _total > 0 ? Math.Clamp((double)_received / _total, 0d, 1d) : 0d;
        }
    }

    public TimeSpan? Eta
    {
        get
        {
            lock (_sync)
            {
                if (_total <= 0 || _speed <= 1) return null;

                var remaining = Math.Max(0, _total - _received);
                return TimeSpan.FromSeconds(remaining / _speed);
            }
        }
    }

    internal void Begin(long total, long alreadyReceived)
    {
        lock (_sync)
        {
            _total = Math.Max(0, total);
            _received = Math.Max(0, alreadyReceived);
            _lastReceived = _received;
            _lastTimestamp = Stopwatch.GetTimestamp();
            _speed = 0;
        }
    }

    internal void Advance(long delta)
    {
        if (delta <= 0) return;

        lock (_sync)
        {
            _received += delta;

            var now = Stopwatch.GetTimestamp();
            var elapsed = (now - _lastTimestamp) / (double)Stopwatch.Frequency;
            if (elapsed < 0.25) return;

            var instant = (_received - _lastReceived) / elapsed;
            _speed = _speed <= 0 ? instant : _speed * 0.7 + instant * 0.3;
            _lastReceived = _received;
            _lastTimestamp = now;
        }
    }

    internal void Finish()
    {
        lock (_sync)
        {
            if (_total > 0) _received = _total;
            _speed = 0;
        }
    }
}
