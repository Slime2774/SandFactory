using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using SandFactory.Shared;
using SandFactory.UI.Models;
using SandFactory.UI.Network;

namespace SandFactory.UI;

/// <summary>
/// ViewModel сервера (завода). Не содержит команд локального управления —
/// принимает команды от удалённых клиентов по TCP, транслирует состояние всем клиентам
/// и отдаёт всю телеметрию в UI через механизм Binding.
/// </summary>
public class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly Sea _sea = new();
    private readonly Conveyor _conveyor = new();
    private readonly SandContainer _container = new();
    private readonly BackgroundWorker _conveyorWorker;
    private readonly RemoteControlServer _remoteServer;
    private readonly Dispatcher? _dispatcher;
    private readonly object _powerLock = new();
    private readonly ManualResetEventSlim _conveyorFinishedEvent = new(true);

    private volatile bool _isRunningFlag;
    private volatile FactoryStateDto _latestSnapshot = new();
    private bool _disposed;

    public ObservableCollection<Transporter> Transporters { get; } = new();
    public ObservableCollection<string> Logs { get; } = new();

    public IReadOnlyList<SandType> SandTypes => Sea.AvailableSandTypes;

    public SandType SelectedSandType
    {
        get => _sea.CurrentSand;
        private set
        {
            if (value == null || _sea.CurrentSand == value) return;
            _sea.CurrentSand = value;
            OnPropertyChanged();
            UpdateFactoryStats();
            AddLog($"Смена сырья: теперь добывается «{value.Name}» ({value.GenerationRate:F0} т/такт).");
        }
    }

    private bool _isAutoBalanceEnabled;
    public bool IsAutoBalanceEnabled
    {
        get => _isAutoBalanceEnabled;
        private set
        {
            if (_isAutoBalanceEnabled == value) return;
            _isAutoBalanceEnabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ConveyorModeText));
            AddLog(value
                ? "[Автоматика] Включен авто-баланс бункера (~60%)."
                : "[Автоматика] Авто-баланс отключен.");
        }
    }

    private bool _isAutoStartTransportersEnabled;
    public bool IsAutoStartTransportersEnabled
    {
        get => _isAutoStartTransportersEnabled;
        private set
        {
            if (_isAutoStartTransportersEnabled == value) return;
            _isAutoStartTransportersEnabled = value;
            _container.IsAutoCycleEnabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(AutoStartModeText));

            if (value)
            {
                AddLog("[Автоматика] Включен цикл накопителя: транспортёры ждут события бункера ≥95%, стоп по событию ≤15%.");
                if (IsRunning && ContainerFillPercentage < 95.0)
                {
                    foreach (var t in Transporters)
                        if (t.IsWorkerRunning) t.Stop();
                }
                else if (IsRunning && ContainerFillPercentage >= 95.0)
                {
                    foreach (var t in Transporters.Where(t => t.IsLineEnabled))
                        if (!t.IsWorkerRunning) t.Start();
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
        private set
        {
            int clamped = Math.Clamp(value, 0, _conveyor.MaxPower);
            lock (_powerLock) { _conveyorPower = clamped; }
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsMainConveyorMoving));
            UpdateFactoryStats();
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
            UpdateFactoryStats();
        }
    }

    public bool IsMainConveyorMoving => IsRunning && ConveyorPower > 0 && !IsContainerFull;

    private double _containerVolume;
    public double ContainerVolume
    {
        get => _containerVolume;
        private set { _containerVolume = value; OnPropertyChanged(); OnPropertyChanged(nameof(BunkerStatusText)); }
    }

    private double _containerFillPercentage;
    public double ContainerFillPercentage
    {
        get => _containerFillPercentage;
        private set { _containerFillPercentage = value; OnPropertyChanged(); OnPropertyChanged(nameof(BunkerStatusText)); }
    }

    public double ContainerMax { get; }

    private double _totalProducedTons;
    public double TotalProducedTons
    {
        get => _totalProducedTons;
        private set { _totalProducedTons = value; OnPropertyChanged(); }
    }

    private int _totalTrips;
    public int TotalTrips
    {
        get => _totalTrips;
        private set { _totalTrips = value; OnPropertyChanged(); }
    }

    private double _totalShippedTons;
    public double TotalShippedTons
    {
        get => _totalShippedTons;
        private set { _totalShippedTons = value; OnPropertyChanged(); }
    }

    private double _totalInflowPerSec;
    public double TotalInflowPerSec
    {
        get => _totalInflowPerSec;
        private set { _totalInflowPerSec = value; OnPropertyChanged(); }
    }

    private double _totalOutflowPerSec;
    public double TotalOutflowPerSec
    {
        get => _totalOutflowPerSec;
        private set { _totalOutflowPerSec = value; OnPropertyChanged(); }
    }

    public double FlowBalancePerSec => TotalInflowPerSec - TotalOutflowPerSec;

    public int EnabledLinesCount => Transporters.Count(t => t.IsLineEnabled);
    public int ActiveWorkersCount => Transporters.Count(t => t.IsWorkerRunning);
    public int TrucksLeavingCount => Transporters.Count(t => t.IsTruckLeaving);

    public string ConveyorModeText => IsAutoBalanceEnabled ? "Авто-баланс (~60%)" : "Ручной (с клиента)";
    public string AutoStartModeText => IsAutoStartTransportersEnabled ? "Авто-цикл (95% / 15%)" : "Постоянный";

    public string FactoryStateText
    {
        get
        {
            if (!IsRunning) return "ОСТАНОВЛЕН";
            if (IsContainerFull) return "ПАУЗА (БУНКЕР ПОЛОН)";
            return "РАБОТАЕТ";
        }
    }

    public string BunkerStatusText
    {
        get
        {
            if (IsContainerFull) return "Полон (100%, ждём ≤ 80%)";
            if (ContainerFillPercentage >= 95.0) return "Верхний порог (≥ 95%)";
            if (ContainerVolume <= 0.001) return "Пуст (0%)";
            if (ContainerFillPercentage <= 15.0) return "Нижний порог (≤ 15%)";
            return "В норме";
        }
    }

    private bool _isRunning;
    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            _isRunning = value;
            _isRunningFlag = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsMainConveyorMoving));
            OnPropertyChanged(nameof(FactoryStateText));
            UpdateFactoryStats();
        }
    }

    private string _statusText = "Ожидание команд от клиента";
    public string StatusText
    {
        get => _statusText;
        private set { _statusText = value; OnPropertyChanged(); }
    }

    private int _connectedClientsCount;
    public int ConnectedClientsCount
    {
        get => _connectedClientsCount;
        private set { _connectedClientsCount = value; OnPropertyChanged(); }
    }

    private string _lastRemoteActionText = "Команд ещё не было";
    public string LastRemoteActionText
    {
        get => _lastRemoteActionText;
        private set { _lastRemoteActionText = value; OnPropertyChanged(); }
    }

    public string ServerEndpoint => _remoteServer.EndpointText;

    public MainViewModel()
    {
        _dispatcher = Application.Current?.Dispatcher;
        ContainerMax = _container.MaxCapacity;
        Transporters.CollectionChanged += Transporters_CollectionChanged;

        // Подписка ViewModel на бункер — только для телеметрии и логов
        _container.LevelChanged += OnContainerLevelChanged;
        _container.ContainerFull += OnContainerFullEvent;
        _container.ContainerBelowFullHysteresis += OnContainerBelowFullEvent;
        _container.HighLevelReached += OnContainerHighLogEvent;
        _container.LowLevelReached += OnContainerLowLogEvent;

        for (int i = 1; i <= 5; i++)
        {
            Transporters.Add(new Transporter(i, _container, () => _isRunningFlag, _dispatcher));
        }

        _conveyorWorker = new BackgroundWorker
        {
            WorkerReportsProgress = true,
            WorkerSupportsCancellation = true
        };
        _conveyorWorker.DoWork += ConveyorWorker_DoWork;
        _conveyorWorker.ProgressChanged += ConveyorWorker_ProgressChanged;
        _conveyorWorker.RunWorkerCompleted += ConveyorWorker_RunWorkerCompleted;

        _remoteServer = new RemoteControlServer(FactoryDefaults.DefaultPort, () => _latestSnapshot);
        _remoteServer.CommandReceived += OnRemoteCommandReceived;
        _remoteServer.ClientsCountChanged += OnClientsCountChanged;
        _remoteServer.ServerLog += AddLog;

        UpdateFactoryStats();
        _latestSnapshot = BuildStateSnapshot();
        _remoteServer.Start();
    }

    private void RunOnUi(Action action)
    {
        if (_disposed) return;

        if (_dispatcher == null || _dispatcher.CheckAccess())
            action();
        else
            _dispatcher.BeginInvoke(() => { if (!_disposed) action(); });
    }

    // ==================== СОБЫТИЯ БУНКЕРА (ТОЛЬКО СТАТИСТИКА И ЛОГИ) ====================

    private void OnContainerLevelChanged(object? sender, ContainerLevelEventArgs e)
    {
        if (e.Delta > 0)
        {
            RunOnUi(() => TotalProducedTons += e.Delta);
        }
    }

    private void OnContainerFullEvent(object? sender, ContainerLevelEventArgs e)
        => AddLog("[Событие бункера] Достигнуто 100%! Конвейер ждёт разгрузки до 80%.");

    private void OnContainerBelowFullEvent(object? sender, ContainerLevelEventArgs e)
        => AddLog($"[Событие бункера] Уровень опустился до {e.FillPercentage:F0}% — конвейер возобновляет подачу.");

    private void OnContainerHighLogEvent(object? sender, ContainerLevelEventArgs e)
        => AddLog($"[Событие бункера] Верхний порог {e.FillPercentage:F0}% (≥95%) — разослано всем подписчикам.");

    private void OnContainerLowLogEvent(object? sender, ContainerLevelEventArgs e)
        => AddLog($"[Событие бункера] Нижний порог {e.FillPercentage:F0}% (≤15%) — разослано всем подписчикам.");

    // ==================== СЕТЕВОЕ УПРАВЛЕНИЕ ОТ КЛИЕНТОВ ====================

    private void OnClientsCountChanged(int count)
    {
        RunOnUi(() =>
        {
            ConnectedClientsCount = count;
            BroadcastState();
        });
    }

    private void OnRemoteCommandReceived(RemoteCommandMessage cmd)
    {
        RunOnUi(() =>
        {
            string who = string.IsNullOrWhiteSpace(cmd.ClientName) ? "Клиент" : cmd.ClientName;
            switch (cmd.Action)
            {
                case "StartAll":
                    StartAll();
                    LastRemoteActionText = $"[{who}] Старт завода";
                    break;

                case "StopAll":
                    StopAll();
                    LastRemoteActionText = $"[{who}] Стоп завода";
                    break;

                case "SetAutoBalance":
                    if (cmd.BoolValue.HasValue)
                    {
                        IsAutoBalanceEnabled = cmd.BoolValue.Value;
                        LastRemoteActionText = $"[{who}] Авто-баланс: {(cmd.BoolValue.Value ? "Вкл" : "Выкл")}";
                    }
                    break;

                case "SetAutoStart":
                    if (cmd.BoolValue.HasValue)
                    {
                        IsAutoStartTransportersEnabled = cmd.BoolValue.Value;
                        LastRemoteActionText = $"[{who}] Авто-цикл 95%: {(cmd.BoolValue.Value ? "Вкл" : "Выкл")}";
                    }
                    break;

                case "SetConveyorPower":
                    if (cmd.IntValue.HasValue)
                    {
                        ConveyorPower = cmd.IntValue.Value;
                        LastRemoteActionText = $"[{who}] Мощность конвейера: {ConveyorPower}%";
                    }
                    break;

                case "SetSandType":
                    var found = SandTypes.FirstOrDefault(s => s.Name == cmd.StringValue);
                    if (found != null)
                    {
                        SelectedSandType = found;
                        LastRemoteActionText = $"[{who}] Порода: {found.Name}";
                    }
                    break;

                case "AddTransporter":
                    AddTransporter();
                    LastRemoteActionText = $"[{who}] Добавлена линия #{Transporters[^1].Id}";
                    break;

                case "RemoveTransporter":
                    if (Transporters.Count > 1)
                    {
                        int removedId = Transporters[^1].Id;
                        RemoveTransporter();
                        LastRemoteActionText = $"[{who}] Удалена линия #{removedId}";
                    }
                    break;

                case "SetTransporterEnabled":
                    if (cmd.TransporterId.HasValue && cmd.BoolValue.HasValue)
                    {
                        var t = Transporters.FirstOrDefault(x => x.Id == cmd.TransporterId.Value);
                        if (t != null)
                        {
                            t.IsLineEnabled = cmd.BoolValue.Value;
                            if (t.IsLineEnabled && IsRunning && (!_container.IsAutoCycleEnabled || _container.IsAtHighLevel))
                                t.Start();
                            LastRemoteActionText = $"[{who}] Линия #{t.Id}: {(t.IsLineEnabled ? "Вкл" : "Выкл")}";
                            AddLog($"[Клиент: {who}] Линия #{t.Id} → {(t.IsLineEnabled ? "Вкл" : "Выкл")}.");
                        }
                    }
                    break;

                case "SetTransporterPower":
                    if (cmd.TransporterId.HasValue && cmd.IntValue.HasValue)
                    {
                        var t = Transporters.FirstOrDefault(x => x.Id == cmd.TransporterId.Value);
                        if (t != null)
                        {
                            t.Power = cmd.IntValue.Value;
                            LastRemoteActionText = $"[{who}] Линия #{t.Id}: {t.Power}%";
                        }
                    }
                    break;
            }

            UpdateFactoryStats();
            BroadcastState();
        });
    }

    // ==================== РАБОТА С КОЛЛЕКЦИЕЙ И СТАТИСТИКОЙ ====================

    private void ConveyorWorker_RunWorkerCompleted(object? sender, RunWorkerCompletedEventArgs e)
    {
        IsRunning = false;
        IsContainerFull = false;
        StatusText = "Остановлен";
        UpdateFactoryStats();
        BroadcastState();
    }

    private void Transporters_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems != null)
        {
            foreach (Transporter t in e.NewItems)
            {
                t.PropertyChanged += Transporter_PropertyChanged;
                t.BunkerEventReacted += AddLog;
            }
        }
        if (e.OldItems != null)
        {
            foreach (Transporter t in e.OldItems)
            {
                t.PropertyChanged -= Transporter_PropertyChanged;
                t.BunkerEventReacted -= AddLog;
            }
        }
        UpdateFactoryStats();
    }

    private void Transporter_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed) return;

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

        TotalInflowPerSec = IsMainConveyorMoving
            ? _sea.BaseGenerationRate * (ConveyorPower / 100.0) * 5.0 // такт конвейера 200 мс (5 раз/с)
            : 0.0;

        TotalOutflowPerSec = Transporters
            .Where(t => t.IsLineEnabled && t.IsWorkerRunning && !t.IsTruckLeaving)
            .Sum(t => t.MaxSpeed * (t.Power / 100.0) * 4.0); // такт транспортёра 250 мс (4 раза/с)

        OnPropertyChanged(nameof(FlowBalancePerSec));
        OnPropertyChanged(nameof(EnabledLinesCount));
        OnPropertyChanged(nameof(ActiveWorkersCount));
        OnPropertyChanged(nameof(TrucksLeavingCount));
        OnPropertyChanged(nameof(FactoryStateText));
        OnPropertyChanged(nameof(BunkerStatusText));
        OnPropertyChanged(nameof(ConveyorModeText));
        OnPropertyChanged(nameof(AutoStartModeText));
    }

    // ==================== УПРАВЛЕНИЕ ПРОИЗВОДСТВОМ ====================

    private void StartAll()
    {
        if (_disposed || _conveyorWorker.IsBusy) return;

        IsRunning = true;
        _conveyorWorker.RunWorkerAsync();

        if (IsAutoStartTransportersEnabled && ContainerFillPercentage < 95.0)
        {
            StatusText = "Наполнение бункера до 95% (линии ждут события)";
            AddLog($"Запуск добычи «{SelectedSandType.Name}»: линии подписаны и ждут события ≥95%.");
        }
        else
        {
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
        var newTransporter = new Transporter(nextId, _container, () => _isRunningFlag, _dispatcher);
        Transporters.Add(newTransporter);

        bool canRunNow = IsRunning && (!IsAutoStartTransportersEnabled || _container.IsAtHighLevel);
        if (canRunNow)
            newTransporter.Start();

        AddLog($"Добавлен Транспортер #{nextId} (подписан на бункер, грузовик {newTransporter.TruckCapacity:F0} т).");
    }

    private void RemoveTransporter()
    {
        if (Transporters.Count <= 1) return;

        var last = Transporters[^1];
        last.Dispose();
        Transporters.RemoveAt(Transporters.Count - 1);

        AddLog($"Удален Транспортер #{last.Id} (отписан от бункера).");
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
                bool containerFull = _container.IsFull;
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

                worker.ReportProgress(0, (_container.CurrentVolume, power, shouldLogOverflow, autoAdjustedPower, _container.IsFull));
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

            string modeTag = IsAutoBalanceEnabled ? " [АВТО]" : "";
            StatusText = IsContainerFull && state.Item2 > 0
                ? $"Конвейер{modeTag}: ПАУЗА (ждём 80%)"
                : $"Конвейер{modeTag}: {state.Item2}% | Бункер: {state.Item1:F1}/{ContainerMax:F0}";

            if (state.Item3)
                AddLog("[Пауза] Бункер 100% — главный конвейер приостановлен.");

            UpdateFactoryStats();
            BroadcastState();
        }
    }

    private FactoryStateDto BuildStateSnapshot()
    {
        return new FactoryStateDto
        {
            IsRunning = IsRunning,
            IsContainerFull = IsContainerFull,
            IsAutoBalanceEnabled = IsAutoBalanceEnabled,
            IsAutoStartTransportersEnabled = IsAutoStartTransportersEnabled,
            ConveyorPower = ConveyorPower,
            MaxPower = MaxPower,
            SelectedSandTypeName = SelectedSandType.Name,
            SandGenerationRate = SelectedSandType.GenerationRate,
            ContainerVolume = ContainerVolume,
            ContainerMax = ContainerMax,
            ContainerFillPercentage = ContainerFillPercentage,
            BunkerStatusText = BunkerStatusText,
            TotalInflowPerSec = TotalInflowPerSec,
            TotalOutflowPerSec = TotalOutflowPerSec,
            FlowBalancePerSec = FlowBalancePerSec,
            TotalProducedTons = TotalProducedTons,
            TotalShippedTons = TotalShippedTons,
            TotalTrips = TotalTrips,
            ConnectedClientsCount = ConnectedClientsCount,
            StatusText = StatusText,
            LastRemoteActionText = LastRemoteActionText,
            SandTypes = SandTypes.Select(s => new SandTypeDto { Name = s.Name, GenerationRate = s.GenerationRate }).ToList(),
            Transporters = Transporters.Select(t => new TransporterStateDto
            {
                Id = t.Id,
                IsLineEnabled = t.IsLineEnabled,
                IsWorkerRunning = t.IsWorkerRunning,
                Power = t.Power,
                CurrentLoad = t.CurrentLoad,
                CurrentTruckSand = t.CurrentTruckSand,
                TruckCapacity = t.TruckCapacity,
                TripsCompleted = t.TripsCompleted,
                TotalSandShipped = t.TotalSandShipped,
                IsTruckLeaving = t.IsTruckLeaving,
                Status = t.Status,
                LastBunkerEvent = t.LastBunkerEvent
            }).ToList(),
            RecentLogs = Logs.Take(25).ToList()
        };
    }

    private void BroadcastState()
    {
        var snapshot = BuildStateSnapshot();
        _latestSnapshot = snapshot;
        _remoteServer.BroadcastState(snapshot);
    }

    private void AddLog(string message)
    {
        RunOnUi(() =>
        {
            Logs.Insert(0, $"[{DateTime.Now:HH:mm:ss}] {message}");
            if (Logs.Count > 60) Logs.RemoveAt(Logs.Count - 1);
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _remoteServer.CommandReceived -= OnRemoteCommandReceived;
        _remoteServer.ClientsCountChanged -= OnClientsCountChanged;
        _remoteServer.ServerLog -= AddLog;
        _remoteServer.Dispose();

        _container.LevelChanged -= OnContainerLevelChanged;
        _container.ContainerFull -= OnContainerFullEvent;
        _container.ContainerBelowFullHysteresis -= OnContainerBelowFullEvent;
        _container.HighLevelReached -= OnContainerHighLogEvent;
        _container.LowLevelReached -= OnContainerLowLogEvent;

        StopAll();
        _conveyorFinishedEvent.Wait(TimeSpan.FromMilliseconds(1000));

        foreach (var transporter in Transporters)
        {
            transporter.PropertyChanged -= Transporter_PropertyChanged;
            transporter.BunkerEventReacted -= AddLog;
            transporter.Dispose();
        }
        Transporters.CollectionChanged -= Transporters_CollectionChanged;

        _conveyorWorker.DoWork -= ConveyorWorker_DoWork;
        _conveyorWorker.ProgressChanged -= ConveyorWorker_ProgressChanged;
        _conveyorWorker.RunWorkerCompleted -= ConveyorWorker_RunWorkerCompleted;
        _conveyorWorker.Dispose();
        _conveyorFinishedEvent.Dispose();

        GC.SuppressFinalize(this);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}