using System.Runtime.InteropServices;

namespace AutoMan.Desktop.Browser;

/// <summary>Throttle process startup independently of the queue's consumer count.</summary>
public sealed class BrowserAdmission
{
    private readonly BrowserSettingsStore _settings;
    private readonly object _gate = new();
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _launching;
    private DateTime _lastCheck;
    private ulong _idle, _total;
    private int _busySamples;
    private ResourceSample _sample = new(null, null, null);

    public BrowserAdmission(BrowserSettingsStore settings)
    {
        _settings = settings;
        settings.Changed += _ => { lock (_gate) Pulse(); };
    }

    public int Launching { get { lock (_gate) return _launching; } }
    public int Limit => _settings.Current.LaunchConcurrency;

    public ResourceSample Resources
    {
        get
        {
            lock (_gate)
            {
                var now = DateTime.UtcNow;
                if (now - _lastCheck < TimeSpan.FromSeconds(1)) return _sample;
                if (now - _lastCheck > TimeSpan.FromSeconds(3)) _busySamples = 0;
                _lastCheck = now;
                var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
                long? available = GlobalMemoryStatusEx(ref memory) ? (long)(memory.AvailablePhysical >> 20) : null;
                int? cpu = null;
                if (GetSystemTimes(out var idle, out var kernel, out var user))
                {
                    var total = kernel + user;
                    if (_total != 0 && total > _total)
                        cpu = Math.Clamp((int)(100 - 100d * (idle - _idle) / (total - _total)), 0, 100);
                    (_idle, _total) = (idle, total);
                }
                _busySamples = cpu >= 97 ? _busySamples + 1 : 0;
                var reason = available < _settings.Current.MinAvailableMemoryMb ? "可用内存不足" :
                    _busySamples >= 5 ? "CPU 持续繁忙" : null;
                return _sample = new(cpu, available, reason);
            }
        }
    }

    public async Task WaitForResourcesAsync(CancellationToken token)
    {
        while (Resources.PauseReason != null)
            await Task.Delay(1000, token).ConfigureAwait(false);
    }

    public async Task<IDisposable> EnterLaunchAsync(CancellationToken token)
    {
        while (true)
        {
            await WaitForResourcesAsync(token).ConfigureAwait(false);
            Task changed;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (_launching < Limit)
                {
                    _launching++;
                    return new Slot(this);
                }
                changed = _changed.Task;
            }
            await changed.WaitAsync(token).ConfigureAwait(false);
        }
    }

    private void Pulse()
    {
        _changed.TrySetResult();
        _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Slot(BrowserAdmission owner) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            lock (owner._gate) { owner._launching--; owner.Pulse(); }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong Physical, AvailablePhysical, PageFile, AvailablePageFile, Virtual, AvailableVirtual, Extended;
    }
    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
}

public sealed record ResourceSample(int? CpuPercent, long? AvailableMb, string? PauseReason);
