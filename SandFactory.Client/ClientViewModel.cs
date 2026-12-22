using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using SandFactory.Client.Network;
using SandFactory.Shared;

namespace SandFactory.Client;

public class TransporterClientItem : INotifyPropertyChanged
{
    private readonly Action<int, bool> _onToggle;
    private readonly Action<int, int> _onPowerChanged;
    private DateTime _lastLocalPowerEditUtc = DateTime.MinValue;

    public int Id { get; }

    private bool _isLineEnabled;
    public bool IsLineEnabled
    {
        get => _isLineEnabled;
        private set
        {
            if (_isLineEnabled == value) return;
            _isLineEnabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ToggleButtonText));
        }
    }

    public string ToggleButtonText => IsLineEnabled ? "Вкл" : "Выкл";

    private int _power;
    public int Power
    {
        get => _power;
        set
        {
            int clamped = Math.Clamp(value, 0, 100);
            if (_power == clamped) return;
            _power = clamped;
            _lastLocalPowerEditUtc = DateTime.UtcNow;
            OnPropertyChanged();
            _onPowerChanged(Id, clamped);
        }
    }

    private bool _isWorkerRunning;
    public bool IsWorkerRunning
    {
        get => _isWorkerRunning;
        private set { _isWorkerRunning = value; OnPropertyChanged(); }
    }

    private double _currentTruckSand;
    public double CurrentTruckSand
    {
        get => _currentTruckSand;
        private set { _currentTruckSand = value; OnPropertyChanged(); }
    }

    private double _truckCapacity;
    public double TruckCapacity
    {
        get => _truckCapacity;
        private set { _truckCapacity = value; OnPropertyChanged(); }
    }

    private int _tripsCompleted;
    public int TripsCompleted
    {
        get => _tripsCompleted;
        private set { _tripsCompleted = value; OnPropertyChanged(); }
    }

    private double _totalSandShipped;
    public double TotalSandShipped
    {
        get => _totalSandShipped;
        private set { _totalSandShipped = value; OnPropertyChanged(); }
    }

    private string _status = string.Empty;
    public string Status
    {
        get => _status;
        private set { _status = value; OnPropertyChanged(); }
    }

    private string _lastBunkerEvent = string.Empty;
    public string LastBunkerEvent
    {
        get => _lastBunkerEvent;
        private set { _lastBunkerEvent = value; OnPropertyChanged(); }
    }

    public ICommand ToggleCommand { get; }

    public TransporterClientItem(TransporterStateDto dto, Action<int, bool> onToggle, Action<int, int> onPowerChanged)
    {
        Id = dto.Id;
        _onToggle = onToggle;
        _onPowerChanged = onPowerChanged;
        ToggleCommand = new RelayCommand(() => _onToggle(Id, !IsLineEnabled));
        UpdateFromServer(dto);
    }

    public void UpdateFromServer(TransporterStateDto dto)
    {
        IsLineEnabled = dto.IsLineEnabled;
        IsWorkerRunning = dto.IsWorkerRunning;
        CurrentTruckSand = dto.CurrentTruckSand;
        TruckCapacity = dto.TruckCapacity;
        TripsCompleted = dto.TripsCompleted;
        TotalSandShipped = dto.TotalSandShipped;
        Status = dto.Status;
        LastBunkerEvent = dto.LastBunkerEvent;

        if ((DateTime.UtcNow - _lastLocalPowerEditUtc).TotalMilliseconds > 350 && _power != dto.Power)
        {
            _power = dto.Power;
            OnPropertyChanged(nameof(Power));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public class ClientViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly RemoteControlClient _client = new();
    private DateTime _lastLocalPowerEditUtc = DateTime.MinValue;
    private DateTime _lastLocalAutoBalanceEditUtc = DateTime.MinValue;
    private DateTime _lastLocalAutoStartEditUtc = DateTime.MinValue;
    private DateTime _lastLocalSandTypeEditUtc = DateTime.MinValue;
    private bool _disposed;

    public ObservableCollection<SandTypeDto> SandTypes { get; } = new();
    public ObservableCollection<TransporterClientItem> Transporters { get; } = new();
    public ObservableCollection<string> RecentLogs { get; } = new();

    private string _host = FactoryDefaults.DefaultHost;
    public string Host { get => _host; set { _host = value; OnPropertyChanged(); } }

    private int _port = FactoryDefaults.DefaultPort;
    public int Port { get => _port; set { _port = value; OnPropertyChanged(); } }

    private string _clientName = $"Пульт-{Random.Shared.Next(1000, 9999)}";
    public string ClientName { get => _clientName; set { _clientName = value; OnPropertyChanged(); } }

    private bool _isConnected;
    public bool IsConnected
    {
        get => _isConnected;
        private set
        {
            _isConnected = value;
            OnPropertyChanged();
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private string _connectionStatus = "Отключён";
    public string ConnectionStatus
    {
        get => _connectionStatus;
        private set { _connectionStatus = value; OnPropertyChanged(); }
    }

    private bool _isRunning;
    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            _isRunning = value;
            OnPropertyChanged();
            CommandManager.InvalidateRequerySuggested();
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
            _lastLocalAutoBalanceEditUtc = DateTime.UtcNow;
            OnPropertyChanged();
            Send("SetAutoBalance", boolValue: value);
        }
    }

    private bool _isAutoStartTransportersEnabled;
    public bool IsAutoStartTransportersEnabled
    {
        get => _isAutoStartTransportersEnabled;
        set
        {
            if (_isAutoStartTransportersEnabled == value) return;
            _isAutoStartTransportersEnabled = value;
            _lastLocalAutoStartEditUtc = DateTime.UtcNow;
            OnPropertyChanged();
            Send("SetAutoStart", boolValue: value);
        }
    }

    private int _conveyorPower;
    public int ConveyorPower
    {
        get => _conveyorPower;
        set
        {
            int clamped = Math.Clamp(value, 0, 100);
            if (_conveyorPower == clamped) return;
            _conveyorPower = clamped;
            _lastLocalPowerEditUtc = DateTime.UtcNow;
            OnPropertyChanged();
            Send("SetConveyorPower", intValue: clamped);
        }
    }

    private string? _selectedSandTypeName;
    public string? SelectedSandTypeName
    {
        get => _selectedSandTypeName;
        set
        {
            if (string.IsNullOrEmpty(value) || _selectedSandTypeName == value) return;
            _selectedSandTypeName = value;
            _lastLocalSandTypeEditUtc = DateTime.UtcNow;
            OnPropertyChanged();
            Send("SetSandType", stringValue: value);
        }
    }

    private double _containerFillPercentage;
    public double ContainerFillPercentage { get => _containerFillPercentage; private set { _containerFillPercentage = value; OnPropertyChanged(); } }

    private double _containerVolume;
    public double ContainerVolume { get => _containerVolume; private set { _containerVolume = value; OnPropertyChanged(); } }

    private double _totalOutflowPerSec;
    public double TotalOutflowPerSec { get => _totalOutflowPerSec; private set { _totalOutflowPerSec = value; OnPropertyChanged(); } }

    private double _totalShippedTons;
    public double TotalShippedTons { get => _totalShippedTons; private set { _totalShippedTons = value; OnPropertyChanged(); } }

    private int _totalTrips;
    public int TotalTrips { get => _totalTrips; private set { _totalTrips = value; OnPropertyChanged(); } }

    private int _connectedClientsCount;
    public int ConnectedClientsCount { get => _connectedClientsCount; private set { _connectedClientsCount = value; OnPropertyChanged(); } }

    private string _statusText = "Нет связи с заводом";
    public string StatusText { get => _statusText; private set { _statusText = value; OnPropertyChanged(); } }

    public ICommand ConnectCommand { get; }
    public ICommand DisconnectCommand { get; }
    public ICommand StartCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand AddTransporterCommand { get; }
    public ICommand RemoveTransporterCommand { get; }

    public ClientViewModel()
    {
        _client.StateReceived += OnStateReceived;
        _client.Disconnected += OnDisconnected;

        ConnectCommand = new RelayCommand(() => _ = ConnectAsync(), () => !IsConnected);
        DisconnectCommand = new RelayCommand(() => _client.Disconnect(), () => IsConnected);
        StartCommand = new RelayCommand(() => Send("StartAll"), () => IsConnected && !IsRunning);
        StopCommand = new RelayCommand(() => Send("StopAll"), () => IsConnected && IsRunning);
        AddTransporterCommand = new RelayCommand(() => Send("AddTransporter"), () => IsConnected);
        RemoveTransporterCommand = new RelayCommand(() => Send("RemoveTransporter"), () => IsConnected && Transporters.Count > 1);
    }

    private async Task ConnectAsync()
    {
        ConnectionStatus = "Подключение...";
        try
        {
            await _client.ConnectAsync(Host.Trim(), Port);
            IsConnected = true;
            ConnectionStatus = $"Подключён к {Host}:{Port}";
        }
        catch (Exception ex)
        {
            IsConnected = false;
            ConnectionStatus = $"Ошибка: {ex.Message}";
        }
    }

    private void OnDisconnected(string reason)
    {
        if (_disposed) return;
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            IsConnected = false;
            ConnectionStatus = reason;
        });
    }

    private void Send(string action, int? transporterId = null, int? intValue = null, bool? boolValue = null, string? stringValue = null)
    {
        if (!IsConnected) return;
        _ = _client.SendCommandAsync(new RemoteCommandMessage
        {
            ClientName = ClientName,
            Action = action,
            TransporterId = transporterId,
            IntValue = intValue,
            BoolValue = boolValue,
            StringValue = stringValue
        });
    }

    private static bool IsGraceExpired(DateTime lastEdit) => (DateTime.UtcNow - lastEdit).TotalMilliseconds > 350;

    private void OnStateReceived(FactoryStateDto state)
    {
        if (_disposed) return;
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;

            IsRunning = state.IsRunning;
            ContainerFillPercentage = state.ContainerFillPercentage;
            ContainerVolume = state.ContainerVolume;
            TotalOutflowPerSec = state.TotalOutflowPerSec;
            TotalShippedTons = state.TotalShippedTons;
            TotalTrips = state.TotalTrips;
            ConnectedClientsCount = state.ConnectedClientsCount;
            StatusText = state.StatusText;

            if (IsGraceExpired(_lastLocalPowerEditUtc) && _conveyorPower != state.ConveyorPower)
            {
                _conveyorPower = state.ConveyorPower;
                OnPropertyChanged(nameof(ConveyorPower));
            }

            if (IsGraceExpired(_lastLocalAutoBalanceEditUtc) && _isAutoBalanceEnabled != state.IsAutoBalanceEnabled)
            {
                _isAutoBalanceEnabled = state.IsAutoBalanceEnabled;
                OnPropertyChanged(nameof(IsAutoBalanceEnabled));
            }

            if (IsGraceExpired(_lastLocalAutoStartEditUtc) && _isAutoStartTransportersEnabled != state.IsAutoStartTransportersEnabled)
            {
                _isAutoStartTransportersEnabled = state.IsAutoStartTransportersEnabled;
                OnPropertyChanged(nameof(IsAutoStartTransportersEnabled));
            }

            if (SandTypes.Count != state.SandTypes.Count)
            {
                SandTypes.Clear();
                foreach (var s in state.SandTypes)
                    SandTypes.Add(s);
            }

            if (IsGraceExpired(_lastLocalSandTypeEditUtc) && _selectedSandTypeName != state.SelectedSandTypeName)
            {
                _selectedSandTypeName = state.SelectedSandTypeName;
                OnPropertyChanged(nameof(SelectedSandTypeName));
            }

            // Синхронизируем коллекцию на месте, не пересоздавая элементы (чтобы Slider не слетал во время перетаскивания)
            var incomingIds = state.Transporters.Select(t => t.Id).ToHashSet();
            for (int i = Transporters.Count - 1; i >= 0; i--)
            {
                if (!incomingIds.Contains(Transporters[i].Id))
                    Transporters.RemoveAt(i);
            }

            foreach (var dto in state.Transporters)
            {
                var existing = Transporters.FirstOrDefault(t => t.Id == dto.Id);
                if (existing != null)
                    existing.UpdateFromServer(dto);
                else
                    Transporters.Add(new TransporterClientItem(
                        dto,
                        (id, enabled) => Send("SetTransporterEnabled", transporterId: id, boolValue: enabled),
                        (id, power) => Send("SetTransporterPower", transporterId: id, intValue: power)));
            }

            RecentLogs.Clear();
            foreach (var log in state.RecentLogs)
                RecentLogs.Add(log);

            CommandManager.InvalidateRequerySuggested();
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _client.StateReceived -= OnStateReceived;
        _client.Disconnected -= OnDisconnected;
        _client.Dispose();
        GC.SuppressFinalize(this);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}