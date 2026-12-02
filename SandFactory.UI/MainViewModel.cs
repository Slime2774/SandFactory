using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows.Input;
using SandFactory.UI.Models;

namespace SandFactory.UI;

/// <summary>
/// Главная ViewModel приложения. Управляет добычей песка на главном конвейере,
/// коллекцией потоков-транспортеров, авто-балансировкой бункера и циклическим авто-стартом при 95%.
/// </summary>
public class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly Sea _sea = new();
    private readonly Conveyor _conveyor = new();
    private readonly SandContainer _container = new();
    private readonly BackgroundWorker _conveyorWorker;
    private readonly object _powerLock = new();
    private readonly ManualResetEventSlim _conveyorFinishedEvent = new(true);

    private bool _autoStartTriggeredAtHighLevel;
    private bool _disposed;

    public ObservableCollection<Transporter> Transporters { get; } = new();
    public ObservableCollection<string> Logs { get; } = new();

    public IReadOnlyList<SandType> SandTypes => Sea.AvailableSandTypes;

    public SandType SelectedSandType
    {
        get => _sea.CurrentSand;
        set
        {
            if (value == null || _sea.CurrentSand == value) return;
            _sea.CurrentSand = value;
            OnPropertyChanged();
            AddLog($"Смена сырья на карьере: теперь добывается «{value.Name}» ({value.GenerationRate:F0} т/такт).");
        }
    }

    private bool _isAutoBalanceEnabled;
    public bool IsAutoBalanceEnabled
    {
        get => _isAutoBalanceEnabled;
        set
        {
            if (_isAutoBalanceEnabled == value) return;
            _isAutoBalanceEnabled = value;
            OnPropertyChanged();
            AddLog(value
                ? "[Автоматика] Включен авто-баланс бункера (удержание уровня ~60%)."
                : "[Автоматика] Авто-баланс отключен (ручное управление).");
        }
    }

    // Флаг циклического режима накопителя: ждём 95% -> включаем линии (у которых IsLineEnabled == true) -> разгружаем до 15% -> стопим
    private bool _isAutoStartTransportersEnabled;
    public bool IsAutoStartTransportersEnabled
    {
        get => _isAutoStartTransportersEnabled;
        set
        {
            if (_isAutoStartTransportersEnabled == value) return;
            _isAutoStartTransportersEnabled = value;
            _autoStartTriggeredAtHighLevel = false;
            OnPropertyChanged();

            if (value)
            {
                AddLog("[Автоматика] Включен цикл накопителя: старт активных линий при ≥ 95%, стоп при ≤ 15%.");
                if (IsRunning && ContainerFillPercentage < 95.0)
                {
                    foreach (var t in Transporters)
                        if (t.IsWorkerRunning) t.Stop();
                }
            }
            else
            {
                AddLog("[Автоматика] Цикл накопителя отключен.");
                if (IsRunning)
                {
                    foreach (var t in Transporters.Where(t => t.IsLineEnabled))
                        if (!t.IsWorkerRunning) t.Start();
                }
            }
        }
    }

    private int _conveyorPower = 50;
    public int ConveyorPower
    {
        get { lock (_powerLock) return _conveyorPower; }
        set
        {
            int clamped = Math.Clamp(value, 0, _conveyor.MaxPower);
            lock (_powerLock) { _conveyorPower = clamped; }
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsMainConveyorMoving));
        }
    }

    public int MaxPower => _conveyor.MaxPower;

    private bool _isContainerFull;
    public bool IsContainerFull
    {
        get => _isContainerFull;
        private set
        {
            if (_isContainerFull == value) return;
            _isContainerFull = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsMainConveyorMoving));
        }
    }

    public bool IsMainConveyorMoving => IsRunning && ConveyorPower > 0 && !IsContainerFull;

    private double _containerVolume;
    public double ContainerVolume
    {
        get => _containerVolume;
        set { _containerVolume = value; OnPropertyChanged(); }
    }

    private double _containerFillPercentage;
    public double ContainerFillPercentage
    {
        get => _containerFillPercentage;
        set { _containerFillPercentage = value; OnPropertyChanged(); }
    }

    public double ContainerMax { get; private set; }

    private int _totalTrips;
    public int TotalTrips
    {
        get => _totalTrips;
        set { _totalTrips = value; OnPropertyChanged(); }
    }

    private double _totalShippedTons;
    public double TotalShippedTons
    {
        get => _totalShippedTons;
        set { _totalShippedTons = value; OnPropertyChanged(); }
    }

    private double _totalOutflowPerSec;
    public double TotalOutflowPerSec
    {
        get => _totalOutflowPerSec;
        set { _totalOutflowPerSec = value; OnPropertyChanged(); }
    }

    private bool _isRunning;
    public bool IsRunning
    {
        get => _isRunning;
        set
        {
            _isRunning = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsMainConveyorMoving));
            UpdateFactoryStats();
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private string _statusText = "Система готова к запуску";
    public string StatusText
    {
        get => _statusText;
        set { _statusText = value; OnPropertyChanged(); }
    }

    public ICommand StartCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand AddTransporterCommand { get; }
    public ICommand RemoveTransporterCommand { get; }

    public MainViewModel()
    {
        ContainerMax = _container.MaxCapacity;
        Transporters.CollectionChanged += Transporters_CollectionChanged;

        for (int i = 1; i <= 5; i++)
        {
            Transporters.Add(new Transporter(i, _container));
        }

        _conveyorWorker = new BackgroundWorker
        {
            WorkerReportsProgress = true,
            WorkerSupportsCancellation = true
        };
        _conveyorWorker.DoWork += ConveyorWorker_DoWork;
        _conveyorWorker.ProgressChanged += ConveyorWorker_ProgressChanged;
        _conveyorWorker.RunWorkerCompleted += ConveyorWorker_RunWorkerCompleted;

        StartCommand = new RelayCommand(StartAll, () => !IsRunning);
        StopCommand = new RelayCommand(StopAll, () => IsRunning);
        AddTransporterCommand = new RelayCommand(AddTransporter);
        RemoveTransporterCommand = new RelayCommand(RemoveTransporter, () => Transporters.Count > 1);
    }

    private void ConveyorWorker_RunWorkerCompleted(object? sender, RunWorkerCompletedEventArgs e)
    {
        IsRunning = false;
        IsContainerFull = false;
        UpdateFactoryStats();
    }

    private void Transporters_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems != null)
        {
            foreach (Transporter t in e.NewItems)
                t.PropertyChanged += Transporter_PropertyChanged;
        }
        if (e.OldItems != null)
        {
            foreach (Transporter t in e.OldItems)
                t.PropertyChanged -= Transporter_PropertyChanged;
        }
        UpdateFactoryStats();
    }

    private void Transporter_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed) return;

        if (sender is Transporter t && e.PropertyName == nameof(Transporter.IsLineEnabled))
        {
            if (!t.IsLineEnabled)
            {
                AddLog($"[Ручное] Линия #{t.Id} переведена в «Выкл» (авто-старт её не запустит).");
            }
            else
            {
                AddLog($"[Ручное] Линия #{t.Id} переведена в «Вкл».");
                bool canRunNow = IsRunning && (!IsAutoStartTransportersEnabled || _autoStartTriggeredAtHighLevel || ContainerFillPercentage >= 95.0);
                if (canRunNow && !t.IsWorkerRunning)
                    t.Start();
            }
        }

        if (e.PropertyName is nameof(Transporter.TripsCompleted)
            or nameof(Transporter.TotalSandShipped)
            or nameof(Transporter.Power)
            or nameof(Transporter.IsTruckLeaving)
            or nameof(Transporter.IsWorkerRunning)
            or nameof(Transporter.IsLineEnabled))
        {
            UpdateFactoryStats();
        }
    }

    private void UpdateFactoryStats()
    {
        TotalTrips = Transporters.Sum(t => t.TripsCompleted);
        TotalShippedTons = Transporters.Sum(t => t.TotalSandShipped);

        TotalOutflowPerSec = Transporters
            .Where(t => t.IsLineEnabled && t.IsWorkerRunning && !t.IsTruckLeaving)
            .Sum(t => t.MaxSpeed * (t.Power / 100.0) * 4.0);
    }

    private void StartAll()
    {
        if (_disposed || _conveyorWorker.IsBusy) return;

        IsRunning = true;
        _autoStartTriggeredAtHighLevel = false;
        _conveyorWorker.RunWorkerAsync();

        if (IsAutoStartTransportersEnabled && ContainerFillPercentage < 95.0)
        {
            StatusText = "Наполнение бункера до 95% (линии в ожидании)";
            AddLog($"Запуск добычи «{SelectedSandType.Name}»: транспортёры включатся при достижении 95%.");
        }
        else
        {
            _autoStartTriggeredAtHighLevel = true;
            StatusText = "Конвейер и транспортеры запущены";
            AddLog($"Запуск завода: добыча сырья «{SelectedSandType.Name}».");
            foreach (var transporter in Transporters.Where(t => t.IsLineEnabled))
                transporter.Start();
        }
    }

    public void StopAll()
    {
        if (_conveyorWorker.IsBusy)
        {
            StatusText = "Остановка...";
            _conveyorWorker.CancelAsync();
        }

        foreach (var transporter in Transporters)
            transporter.Stop();

        if (!_disposed)
            AddLog("Работа всех потоков остановлена.");
    }

    private void AddTransporter()
    {
        int nextId = Transporters.Count + 1;
        var newTransporter = new Transporter(nextId, _container);
        Transporters.Add(newTransporter);

        bool canRunNow = IsRunning && (!IsAutoStartTransportersEnabled || _autoStartTriggeredAtHighLevel);
        if (canRunNow)
            newTransporter.Start();

        AddLog($"Добавлен Транспортер #{nextId} и грузовик #{nextId} ({newTransporter.TruckCapacity:F0} т).");
        CommandManager.InvalidateRequerySuggested();
    }

    private void RemoveTransporter()
    {
        if (Transporters.Count <= 1) return;

        var last = Transporters[^1];
        last.Dispose();
        Transporters.RemoveAt(Transporters.Count - 1);

        AddLog($"Удален Транспортер #{last.Id}.");
        CommandManager.InvalidateRequerySuggested();
    }

    private int CalculateAutoBalancedPower(double currentVolume)
    {
        double fillPercent = ContainerMax > 0 ? (currentVolume / ContainerMax) * 100.0 : 0;

        if (fillPercent >= 90.0) return 0;
        if (fillPercent <= 30.0) return 100;

        double error = 60.0 - fillPercent;
        int targetPower = (int)Math.Round(55.0 + error * 1.5);
        return Math.Clamp(targetPower, 5, 100);
    }

    private void ConveyorWorker_DoWork(object? sender, DoWorkEventArgs e)
    {
        _conveyorFinishedEvent.Reset();
        try
        {
            var worker = (BackgroundWorker)sender!;
            int overflowLogCooldown = 0;

            while (!worker.CancellationPending)
            {
                double currentVolBefore = _container.CurrentVolume;
                int? autoAdjustedPower = null;

                if (IsAutoBalanceEnabled)
                {
                    int calculated = CalculateAutoBalancedPower(currentVolBefore);
                    if (calculated != ConveyorPower)
                    {
                        lock (_powerLock) { _conveyorPower = calculated; }
                        autoAdjustedPower = calculated;
                    }
                }

                int power = ConveyorPower;

                // Гистерезис: стопимся на 100%, а возобновляем работу только когда бункер разгрузится до <= 80%
                bool containerFull = _isContainerFull
                    ? currentVolBefore > ContainerMax * 0.80
                    : currentVolBefore >= ContainerMax - 0.001;

                bool shouldLogOverflow = false;

                if (containerFull && power > 0)
                {
                    if (overflowLogCooldown <= 0)
                    {
                        shouldLogOverflow = true;
                        overflowLogCooldown = 25;
                    }
                    else
                    {
                        overflowLogCooldown--;
                    }
                }
                else
                {
                    overflowLogCooldown = 0;
                    double generatedSand = _sea.BaseGenerationRate * (power / 100.0);
                    if (generatedSand > 0)
                    {
                        _container.TryAddSand(generatedSand);
                    }
                }

                double currentVolAfter = _container.CurrentVolume;
                bool isFullAfter = containerFull
                    ? currentVolAfter > ContainerMax * 0.80
                    : currentVolAfter >= ContainerMax - 0.001;

                worker.ReportProgress(0, (currentVolAfter, power, shouldLogOverflow, autoAdjustedPower, isFullAfter));
                Thread.Sleep(200);
            }

            e.Cancel = true;
        }
        finally
        {
            _conveyorFinishedEvent.Set();
        }
    }

    private void ConveyorWorker_ProgressChanged(object? sender, ProgressChangedEventArgs e)
    {
        if (_disposed) return;

        if (e.UserState is ValueTuple<double, int, bool, int?, bool> state)
        {
            if (state.Item4.HasValue)
            {
                OnPropertyChanged(nameof(ConveyorPower));
                OnPropertyChanged(nameof(IsMainConveyorMoving));
            }

            IsContainerFull = state.Item5;
            ContainerVolume = state.Item1;
            ContainerFillPercentage = ContainerMax > 0 ? (state.Item1 / ContainerMax) * 100.0 : 0;

            // ЦИКЛИЧЕСКАЯ АВТОМАТИКА (95% -> СТАРТ только включённых линий, 15% -> СТОП)
            if (IsAutoStartTransportersEnabled && IsRunning)
            {
                if (ContainerFillPercentage >= 95.0 && !_autoStartTriggeredAtHighLevel)
                {
                    _autoStartTriggeredAtHighLevel = true;

                    // Запускаем только те линии, где переключатель стоит в "Вкл" (IsLineEnabled == true)
                    var enabledLines = Transporters.Where(t => t.IsLineEnabled).ToList();
                    foreach (var t in enabledLines)
                    {
                        if (t.Power == 0) t.Power = 50;
                        if (!t.IsWorkerRunning) t.Start();
                    }

                    AddLog($"[Авто-цикл] Бункер полон ({ContainerFillPercentage:F0}%) — запущено {enabledLines.Count} из {Transporters.Count} линий.");
                }
                else if (ContainerFillPercentage <= 15.0 && _autoStartTriggeredAtHighLevel)
                {
                    _autoStartTriggeredAtHighLevel = false;
                    foreach (var t in Transporters)
                    {
                        if (t.IsWorkerRunning) t.Stop();
                    }
                    AddLog($"[Авто-цикл] Бункер разгружен ({ContainerFillPercentage:F0}%) — линии остановлены до нового набора 95%.");
                }
            }

            string modeTag = IsAutoBalanceEnabled ? " [АВТО]" : "";
            if (IsContainerFull && state.Item2 > 0)
                StatusText = $"Конвейер{modeTag}: ПАУЗА (ждём разгрузки до 80%)";
            else
                StatusText = $"Конвейер{modeTag}: {state.Item2}% | Бункер: {state.Item1:F1} / {ContainerMax:F0}";

            if (state.Item3)
            {
                AddLog("[Пауза] Бункер заполнен на 100%! Главный конвейер остановлен до освобождения места.");
            }
        }
    }

    private void AddLog(string message)
    {
        Logs.Insert(0, $"[{DateTime.Now:HH:mm:ss}] {message}");
        if (Logs.Count > 50) Logs.RemoveAt(Logs.Count - 1);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        StopAll();
        _conveyorFinishedEvent.Wait(TimeSpan.FromMilliseconds(1000));

        foreach (var transporter in Transporters)
        {
            transporter.PropertyChanged -= Transporter_PropertyChanged;
            transporter.Dispose();
        }
        Transporters.CollectionChanged -= Transporters_CollectionChanged;

        _conveyorWorker.DoWork -= ConveyorWorker_DoWork;
        _conveyorWorker.ProgressChanged -= ConveyorWorker_ProgressChanged;
        _conveyorWorker.RunWorkerCompleted -= ConveyorWorker_RunWorkerCompleted;
        _conveyorWorker.Dispose(); //Освобождаем внутренние ресурсы компонента BackgroundWorker
        _conveyorFinishedEvent.Dispose(); // Освобождаем системные дескриптор 

        GC.SuppressFinalize(this); // Объект уже очистил все свои ресурсы, поэтому не ставь его в очередь
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}