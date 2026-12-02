using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows.Input;

namespace SandFactory.UI.Models;

/// <summary>
/// Модель одной линии отгрузки (ленточный транспортер + самосвал).
/// Каждый экземпляр работает в собственном фоновом потоке через BackgroundWorker.
/// </summary>
public class Transporter : INotifyPropertyChanged, IDisposable
{
    private readonly SandContainer _container;       // Ссылка на общий потокобезопасный бункер
    private readonly BackgroundWorker _worker;       // Фоновый поток конкретного транспортера
    private readonly object _powerLock = new();      // Монитор для безопасного чтения/записи мощности из разных потоков
    private readonly ManualResetEventSlim _workFinishedEvent = new(true); // Сигнал завершения фонового потока
    private bool _disposed;

    public int Id { get; }                           // Порядковый номер линии (1, 2, 3...)
    public double MaxSpeed { get; set; } = 3.0;      // Максимальный объем песка (тонн), забираемый за 1 такт (250 мс) при 100% мощности

    // Состояние линии: true — включена (Вкл), false — выключена пользователем (Выкл, авто-старт её не трогает)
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
                Status = "Выключен вручную";
            }
            else if (!IsWorkerRunning)
            {
                Status = "Готов к запуску";
            }
        }
    }

    // Текст на кнопке управления конкретной линией
    public string ToggleButtonText => IsLineEnabled ? "Вкл" : "Выкл";

    // Команда переключения Вкл / Выкл для конкретной линии
    public ICommand ToggleLineCommand { get; }

    // Мощность транспортера (0 - 100%), регулируется ползунком прямо на корпусе ленты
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

    // Коэффициент реальной загрузки ленты (от 0.0 до 1.0) на текущем такте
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

    // Флаг активности фонового потока (true после запуска, false после остановки)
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

    // Лента крутится ТОЛЬКО если: линия включена (Вкл), поток запущен, мощность > 0, грузовик на месте и есть песок
    public bool IsBeltMoving => IsLineEnabled && IsWorkerRunning && Power > 0 && !IsTruckLeaving && _currentLoad > 0.01;

    // Кучки песка и пыль отображаются, когда лента движется с заметной нагрузкой
    public bool IsCarryingSand => IsBeltMoving && _currentLoad > 0.05;

    // Случайная грузоподъемность текущего самосвала (10 - 30 тонн)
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

    // Текущий вес песка в кузове самосвала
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

    // Визуальная высота слоя песка в кузове (масштабируется от 0 до 20 пикселей)
    public double TruckFillHeight => TruckCapacity > 0
        ? Math.Clamp((_currentTruckSand / TruckCapacity) * 20.0, 0, 20.0)
        : 0;

    // Флаг отъезда заполненного грузовика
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

    // Счетчик завершенных рейсов по этой линии
    private int _tripsCompleted;
    public int TripsCompleted
    {
        get => _tripsCompleted;
        set { _tripsCompleted = value; OnPropertyChanged(); }
    }

    // Общий тоннаж песка, вывезенного с этой линии за все время
    private double _totalSandShipped;
    public double TotalSandShipped
    {
        get => _totalSandShipped;
        set { _totalSandShipped = value; OnPropertyChanged(); }
    }

    // Текстовый статус работы линии для отображения в UI
    private string _status = "Ожидание";
    public string Status
    {
        get => _status;
        set { _status = value; OnPropertyChanged(); }
    }

    public Transporter(int id, SandContainer container)
    {
        Id = id;
        _container = container;
        _truckCapacity = GenerateRandomCapacity();

        // Команда переключения Вкл / Выкл для конкретной линии
        ToggleLineCommand = new RelayCommand(() => IsLineEnabled = !IsLineEnabled);

        _worker = new BackgroundWorker
        {
            WorkerReportsProgress = true,
            WorkerSupportsCancellation = true
        };

        _worker.DoWork += Worker_DoWork;
        _worker.ProgressChanged += Worker_ProgressChanged;
        _worker.RunWorkerCompleted += Worker_RunWorkerCompleted;
    }

    private void UpdateVisualFlags()
    {
        OnPropertyChanged(nameof(IsBeltMoving));
        OnPropertyChanged(nameof(IsCarryingSand));
    }

    private static double GenerateRandomCapacity() => Random.Shared.Next(10, 31);

    /// <summary>
    /// Запускает асинхронный цикл транспортера (если линия в состоянии "Вкл").
    /// </summary>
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

    /// <summary>
    /// Запрашивает мягкую остановку фонового потока.
    /// </summary>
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
                    worker.ReportProgress(0, (0.0, 0.0, localTruckSand, false));
                    Thread.Sleep(250);
                    continue;
                }

                double spaceLeft = localCapacity - localTruckSand;
                double request = Math.Min(effectiveSpeed, spaceLeft);
                double taken = _container.TakeSand(request);

                localTruckSand += taken;
                double loadRatio = effectiveSpeed > 0 ? taken / effectiveSpeed : 0;

                worker.ReportProgress(0, (loadRatio, taken, localTruckSand, true));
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
        else if (e.UserState is ValueTuple<double, double, double, bool> state)
        {
            CurrentLoad = state.Item1;
            TotalSandShipped += state.Item2;
            CurrentTruckSand = state.Item3;

            if (!state.Item4)
                Status = "Остановлен (0%)";
            else
                Status = state.Item2 > 0 ? "Грузит грузовик" : "Пауза: бак пуст";
        }
    }

    private void Worker_RunWorkerCompleted(object? sender, RunWorkerCompletedEventArgs e)
    {
        IsWorkerRunning = false;
        CurrentLoad = 0;
        IsTruckLeaving = false;
        Status = IsLineEnabled ? "Остановлен" : "Выключен вручную";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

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