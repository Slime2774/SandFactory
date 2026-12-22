using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace SandFactory.UI.Models;

/// <summary>
/// Модель одной линии отгрузки. Подписывается на события SandContainer и работает в своём BackgroundWorker.
/// </summary>
public class Transporter : INotifyPropertyChanged, IDisposable
{
    private readonly SandContainer _container;
    private readonly Func<bool> _isFactoryRunning;
    private readonly Dispatcher? _dispatcher;
    private readonly BackgroundWorker _worker;
    private readonly object _powerLock = new();
    private readonly ManualResetEventSlim _workFinishedEvent = new(true);

    private volatile bool _isContainerEmpty;
    private bool _disposed;

    public int Id { get; }
    public double MaxSpeed { get; set; } = 3.0;

    /// <summary>Лог-уведомление о реакции транспортёра на событие бункера.</summary>
    public event Action<string>? BunkerEventReacted;

    private bool _isLineEnabled = true;
    public bool IsLineEnabled
    {
        get => _isLineEnabled;
        set
        {
            if (_isLineEnabled == value) return;
            _isLineEnabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ToggleButtonText));
            UpdateVisualFlags();

            if (!_isLineEnabled)
            {
                Stop();
                Status = "Выключен клиентом";
            }
            else if (!IsWorkerRunning)
            {
                Status = "Готов к запуску";
            }
        }
    }

    public string ToggleButtonText => IsLineEnabled ? "Вкл" : "Выкл";

    private int _power = 50;
    public int Power
    {
        get { lock (_powerLock) return _power; }
        set
        {
            int clamped = Math.Clamp(value, 0, 100);
            lock (_powerLock) { _power = clamped; }
            OnPropertyChanged();
            UpdateVisualFlags();
        }
    }

    private double _currentLoad;
    public double CurrentLoad
    {
        get => _currentLoad;
        set
        {
            _currentLoad = value;
            OnPropertyChanged();
            UpdateVisualFlags();
        }
    }

    private bool _isWorkerRunning;
    public bool IsWorkerRunning
    {
        get => _isWorkerRunning;
        private set
        {
            _isWorkerRunning = value;
            OnPropertyChanged();
            UpdateVisualFlags();
        }
    }

    public bool IsBeltMoving => IsLineEnabled && IsWorkerRunning && Power > 0 && !IsTruckLeaving && _currentLoad > 0.01;
    public bool IsCarryingSand => IsBeltMoving && _currentLoad > 0.05;

    private double _truckCapacity;
    public double TruckCapacity
    {
        get => _truckCapacity;
        set
        {
            _truckCapacity = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TruckFillHeight));
        }
    }

    private double _currentTruckSand;
    public double CurrentTruckSand
    {
        get => _currentTruckSand;
        set
        {
            _currentTruckSand = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TruckFillHeight));
        }
    }

    public double TruckFillHeight => TruckCapacity > 0
        ? Math.Clamp((_currentTruckSand / TruckCapacity) * 20.0, 0, 20.0)
        : 0;

    private bool _isTruckLeaving;
    public bool IsTruckLeaving
    {
        get => _isTruckLeaving;
        set
        {
            _isTruckLeaving = value;
            OnPropertyChanged();
            UpdateVisualFlags();
        }
    }

    private int _tripsCompleted;
    public int TripsCompleted
    {
        get => _tripsCompleted;
        set { _tripsCompleted = value; OnPropertyChanged(); }
    }

    private double _totalSandShipped;
    public double TotalSandShipped
    {
        get => _totalSandShipped;
        set { _totalSandShipped = value; OnPropertyChanged(); }
    }

    private string _status = "Ожидание";
    public string Status
    {
        get => _status;
        set { _status = value; OnPropertyChanged(); }
    }

    private string _lastBunkerEvent = "Ожидание событий";
    public string LastBunkerEvent
    {
        get => _lastBunkerEvent;
        private set { _lastBunkerEvent = value; OnPropertyChanged(); }
    }

    public Transporter(int id, SandContainer container, Func<bool> isFactoryRunning, Dispatcher? dispatcher = null)
    {
        Id = id;
        _container = container;
        _isFactoryRunning = isFactoryRunning;
        _dispatcher = dispatcher ?? Application.Current?.Dispatcher;
        _truckCapacity = GenerateRandomCapacity();
        _isContainerEmpty = _container.IsEmpty;

        _worker = new BackgroundWorker
        {
            WorkerReportsProgress = true,
            WorkerSupportsCancellation = true
        };

        _worker.DoWork += Worker_DoWork;
        _worker.ProgressChanged += Worker_ProgressChanged;
        _worker.RunWorkerCompleted += Worker_RunWorkerCompleted;

        // Подписка на события бункера
        _container.HighLevelReached += OnContainerHighLevelReached;
        _container.LowLevelReached += OnContainerLowLevelReached;
        _container.ContainerEmpty += OnContainerEmpty;
        _container.SandAvailable += OnContainerSandAvailable;
    }

    private void RunOnUi(Action action)
    {
        if (_disposed) return;

        if (_dispatcher == null || _dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (!_disposed) action();
            });
        }
    }

    // ==================== ОБРАБОТЧИКИ ПОДПИСКИ НА БУНКЕР ====================

    private void OnContainerHighLevelReached(object? sender, ContainerLevelEventArgs e)
    {
        if (_disposed) return;

        // RunWorkerAsync() обязательно вызываем на UI-потоке, чтобы BackgroundWorker поймал правильный SynchronizationContext
        RunOnUi(() =>
        {
            LastBunkerEvent = $"≥95% ({e.FillPercentage:F0}%)";
            if (_container.IsAutoCycleEnabled && _isFactoryRunning() && IsLineEnabled && !IsWorkerRunning)
            {
                if (Power == 0) Power = 50;
                Start();
                BunkerEventReacted?.Invoke($"[Подписка] Линия #{Id} получила событие «≥95%» и запустилась.");
            }
        });
    }

    private void OnContainerLowLevelReached(object? sender, ContainerLevelEventArgs e)
    {
        if (_disposed) return;

        RunOnUi(() =>
        {
            LastBunkerEvent = $"≤15% ({e.FillPercentage:F0}%)";
            if (_container.IsAutoCycleEnabled && IsWorkerRunning)
            {
                Stop();
                BunkerEventReacted?.Invoke($"[Подписка] Линия #{Id} получила событие «≤15%» и остановилась.");
            }
        });
    }

    private void OnContainerEmpty(object? sender, ContainerLevelEventArgs e)
    {
        _isContainerEmpty = true;
        RunOnUi(() => LastBunkerEvent = "Бункер пуст (0%)");
    }

    private void OnContainerSandAvailable(object? sender, ContainerLevelEventArgs e)
    {
        _isContainerEmpty = false;
        RunOnUi(() => LastBunkerEvent = "Песок поступил");
    }

    // =========================================================================

    private void UpdateVisualFlags()
    {
        OnPropertyChanged(nameof(IsBeltMoving));
        OnPropertyChanged(nameof(IsCarryingSand));
    }

    private static double GenerateRandomCapacity() => Random.Shared.Next(10, 31);

    public void Start()
    {
        if (_disposed || !IsLineEnabled) return;

        if (!_worker.IsBusy)
        {
            IsWorkerRunning = true;
            Status = "Работает";
            _worker.RunWorkerAsync();
        }
    }

    public void Stop()
    {
        if (_worker.IsBusy)
        {
            _worker.CancelAsync();
        }
    }

    private void Worker_DoWork(object? sender, DoWorkEventArgs e)
    {
        _workFinishedEvent.Reset();
        try
        {
            var worker = (BackgroundWorker)sender!;
            double localTruckSand = 0;
            double localCapacity = TruckCapacity;

            while (!worker.CancellationPending)
            {
                if (localTruckSand >= localCapacity)
                {
                    worker.ReportProgress(1, localTruckSand);
                    Thread.Sleep(1050);

                    if (worker.CancellationPending) break;

                    localTruckSand = 0;
                    localCapacity = GenerateRandomCapacity();
                    worker.ReportProgress(2, localCapacity);
                    continue;
                }

                int currentPower = Power;
                double effectiveSpeed = MaxSpeed * (currentPower / 100.0);

                if (effectiveSpeed <= 0.001)
                {
                    worker.ReportProgress(0, (0.0, 0.0, localTruckSand, false, false));
                    Thread.Sleep(250);
                    continue;
                }

                // Реакция на событие бункера ContainerEmpty — не долбим пустой бункер впустую
                if (_isContainerEmpty)
                {
                    worker.ReportProgress(0, (0.0, 0.0, localTruckSand, true, true));
                    Thread.Sleep(250);
                    continue;
                }

                double spaceLeft = localCapacity - localTruckSand;
                double request = Math.Min(effectiveSpeed, spaceLeft);
                double taken = _container.TakeSand(request);

                localTruckSand += taken;
                double loadRatio = effectiveSpeed > 0 ? taken / effectiveSpeed : 0;

                worker.ReportProgress(0, (loadRatio, taken, localTruckSand, true, taken <= 0.0001));
                Thread.Sleep(250);
            }

            e.Cancel = true;
        }
        finally
        {
            _workFinishedEvent.Set();
        }
    }

    private void Worker_ProgressChanged(object? sender, ProgressChangedEventArgs e)
    {
        if (_disposed || !IsLineEnabled) return;

        if (e.ProgressPercentage == 1)
        {
            CurrentLoad = 0;
            IsTruckLeaving = true;
            TripsCompleted++;
            Status = "Пауза: грузовик уезжает ➔";
        }
        else if (e.ProgressPercentage == 2 && e.UserState is double newCapacity)
        {
            CurrentTruckSand = 0;
            TruckCapacity = newCapacity;
            IsTruckLeaving = false;
            Status = $"Новый грузовик ({newCapacity:F0} т)";
        }
        else if (e.UserState is ValueTuple<double, double, double, bool, bool> state)
        {
            CurrentLoad = state.Item1;
            TotalSandShipped += state.Item2;
            CurrentTruckSand = state.Item3;

            if (!state.Item4)
                Status = "Остановлен (0%)";
            else if (state.Item5)
                Status = "Пауза (подписка): бункер пуст";
            else
                Status = "Грузит грузовик";
        }
    }

    private void Worker_RunWorkerCompleted(object? sender, RunWorkerCompletedEventArgs e)
    {
        IsWorkerRunning = false;
        CurrentLoad = 0;
        IsTruckLeaving = false;
        Status = IsLineEnabled ? "Остановлен" : "Выключен клиентом";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // Обязательно отписываемся от бункера, чтобы не было утечек памяти
        _container.HighLevelReached -= OnContainerHighLevelReached;
        _container.LowLevelReached -= OnContainerLowLevelReached;
        _container.ContainerEmpty -= OnContainerEmpty;
        _container.SandAvailable -= OnContainerSandAvailable;

        Stop();
        _workFinishedEvent.Wait(TimeSpan.FromMilliseconds(1500));

        _worker.DoWork -= Worker_DoWork;
        _worker.ProgressChanged -= Worker_ProgressChanged;
        _worker.RunWorkerCompleted -= Worker_RunWorkerCompleted;
        _worker.Dispose();
        _workFinishedEvent.Dispose();

        GC.SuppressFinalize(this);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}