using System;

namespace SandFactory.UI.Models;

public class ContainerLevelEventArgs : EventArgs
{
    public double CurrentVolume { get; }
    public double MaxCapacity { get; }
    public double FillPercentage => MaxCapacity > 0 ? (CurrentVolume / MaxCapacity) * 100.0 : 0;
    public double Delta { get; }
    public string Reason { get; }

    public ContainerLevelEventArgs(double currentVolume, double maxCapacity, double delta, string reason)
    {
        CurrentVolume = currentVolume;
        MaxCapacity = maxCapacity;
        Delta = delta;
        Reason = reason;
    }
}

public class SandContainer
{
    private readonly object _syncLock = new();
    private double _currentVolume;
    private bool _isAtHighLevel;
    private bool _isAtLowLevel = true;
    private bool _isFull;
    private bool _isEmpty = true;
    private bool _isAutoCycleEnabled;

    public double MaxCapacity { get; } = 100.0;
    public double HighLevelThresholdPercent { get; } = 95.0;
    public double LowLevelThresholdPercent { get; } = 15.0;
    public double ResumeAfterFullPercent { get; } = 80.0;

    // События бункера — на них подписываются транспортёры и ViewModel
    public event EventHandler<ContainerLevelEventArgs>? LevelChanged;
    public event EventHandler<ContainerLevelEventArgs>? HighLevelReached;
    public event EventHandler<ContainerLevelEventArgs>? LowLevelReached;
    public event EventHandler<ContainerLevelEventArgs>? ContainerEmpty;
    public event EventHandler<ContainerLevelEventArgs>? SandAvailable;
    public event EventHandler<ContainerLevelEventArgs>? ContainerFull;
    public event EventHandler<ContainerLevelEventArgs>? ContainerBelowFullHysteresis;

    public double CurrentVolume
    {
        get { lock (_syncLock) return _currentVolume; }
    }

    public double FillPercentage
    {
        get { lock (_syncLock) return FillPercentCore(); }
    }

    public bool IsAtHighLevel
    {
        get { lock (_syncLock) return _isAtHighLevel; }
    }

    public bool IsFull
    {
        get { lock (_syncLock) return _isFull; }
    }

    public bool IsEmpty
    {
        get { lock (_syncLock) return _isEmpty; }
    }

    public bool IsAutoCycleEnabled
    {
        get { lock (_syncLock) return _isAutoCycleEnabled; }
        set { lock (_syncLock) _isAutoCycleEnabled = value; }
    }

    private double FillPercentCore() => MaxCapacity > 0 ? (_currentVolume / MaxCapacity) * 100.0 : 0;

    public bool TryAddSand(double amount)
    {
        if (amount <= 0) return !IsFull;

        ContainerLevelEventArgs? snapshot;
        bool accepted = true;
        double actualDelta;
        bool raiseAvailable = false;
        bool raiseHigh = false;
        bool raiseFull = false;

        lock (_syncLock)
        {
            double prev = _currentVolume;
            _currentVolume += amount;

            if (_currentVolume >= MaxCapacity)
            {
                _currentVolume = MaxCapacity;
                accepted = false;
            }

            actualDelta = _currentVolume - prev;
            double fill = FillPercentCore();

            if (_isEmpty && _currentVolume > 0.001)
            {
                _isEmpty = false;
                raiseAvailable = true;
            }

            if (fill > LowLevelThresholdPercent + 5.0)
                _isAtLowLevel = false;

            if (!_isAtHighLevel && fill >= HighLevelThresholdPercent)
            {
                _isAtHighLevel = true;
                _isAtLowLevel = false;
                raiseHigh = true;
            }

            if (!_isFull && _currentVolume >= MaxCapacity - 0.001)
            {
                _isFull = true;
                raiseFull = true;
            }

            snapshot = new ContainerLevelEventArgs(_currentVolume, MaxCapacity, actualDelta, "Добавление");
        }

        // ВАЖНО: все события вызываем строго ВНЕ lock (_syncLock), чтобы исключить deadlock
        if (actualDelta > 0) LevelChanged?.Invoke(this, snapshot);
        if (raiseAvailable) SandAvailable?.Invoke(this, snapshot);
        if (raiseHigh) HighLevelReached?.Invoke(this, snapshot);
        if (raiseFull) ContainerFull?.Invoke(this, snapshot);

        return accepted;
    }

    public double TakeSand(double requestedAmount)
    {
        if (requestedAmount <= 0) return 0;

        ContainerLevelEventArgs? snapshot;
        double taken;
        bool raiseEmpty = false;
        bool raiseLow = false;
        bool raiseResumedFromFull = false;

        lock (_syncLock)
        {
            taken = requestedAmount > _currentVolume ? _currentVolume : requestedAmount;
            _currentVolume -= taken;

            if (_currentVolume <= 0.001)
                _currentVolume = 0;

            double fill = FillPercentCore();

            if (!_isEmpty && _currentVolume <= 0.001)
            {
                _isEmpty = true;
                raiseEmpty = true;
            }

            if (fill < HighLevelThresholdPercent - 5.0)
                _isAtHighLevel = false;

            if (!_isAtLowLevel && fill <= LowLevelThresholdPercent)
            {
                _isAtLowLevel = true;
                raiseLow = true;
            }

            if (_isFull && fill <= ResumeAfterFullPercent)
            {
                _isFull = false;
                raiseResumedFromFull = true;
            }

            snapshot = new ContainerLevelEventArgs(_currentVolume, MaxCapacity, -taken, "Забор");
        }

        if (taken > 0) LevelChanged?.Invoke(this, snapshot);
        if (raiseEmpty) ContainerEmpty?.Invoke(this, snapshot);
        if (raiseLow) LowLevelReached?.Invoke(this, snapshot);
        if (raiseResumedFromFull) ContainerBelowFullHysteresis?.Invoke(this, snapshot);

        return taken;
    }
}