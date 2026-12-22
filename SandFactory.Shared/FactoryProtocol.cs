using System.Collections.Generic;

namespace SandFactory.Shared;

public static class FactoryDefaults
{
    public const string DefaultHost = "127.0.0.1";
    public const int DefaultPort = 5555;
}

/// <summary>Команда от клиента (пульта) к серверу (заводу).</summary>
public class RemoteCommandMessage
{
    public string ClientName { get; set; } = "Клиент";
    public string Action { get; set; } = string.Empty;
    public int? TransporterId { get; set; }
    public int? IntValue { get; set; }
    public bool? BoolValue { get; set; }
    public string? StringValue { get; set; }
}

public class SandTypeDto
{
    public string Name { get; set; } = string.Empty;
    public double GenerationRate { get; set; }
}

public class TransporterStateDto
{
    public int Id { get; set; }
    public bool IsLineEnabled { get; set; }
    public bool IsWorkerRunning { get; set; }
    public int Power { get; set; }
    public double CurrentLoad { get; set; }
    public double CurrentTruckSand { get; set; }
    public double TruckCapacity { get; set; }
    public int TripsCompleted { get; set; }
    public double TotalSandShipped { get; set; }
    public bool IsTruckLeaving { get; set; }
    public string Status { get; set; } = string.Empty;
    public string LastBunkerEvent { get; set; } = string.Empty;
}

/// <summary>Снимок состояния всего завода, рассылаемый сервером всем клиентам.</summary>
public class FactoryStateDto
{
    public bool IsRunning { get; set; }
    public bool IsContainerFull { get; set; }
    public bool IsAutoBalanceEnabled { get; set; }
    public bool IsAutoStartTransportersEnabled { get; set; }
    public int ConveyorPower { get; set; }
    public int MaxPower { get; set; } = 100;
    public string SelectedSandTypeName { get; set; } = string.Empty;
    public double SandGenerationRate { get; set; }
    public double ContainerVolume { get; set; }
    public double ContainerMax { get; set; } = 100.0;
    public double ContainerFillPercentage { get; set; }
    public string BunkerStatusText { get; set; } = string.Empty;
    public double TotalInflowPerSec { get; set; }
    public double TotalOutflowPerSec { get; set; }
    public double FlowBalancePerSec { get; set; }
    public double TotalProducedTons { get; set; }
    public double TotalShippedTons { get; set; }
    public int TotalTrips { get; set; }
    public int ConnectedClientsCount { get; set; }
    public string StatusText { get; set; } = string.Empty;
    public string LastRemoteActionText { get; set; } = string.Empty;
    public List<SandTypeDto> SandTypes { get; set; } = new();
    public List<TransporterStateDto> Transporters { get; set; } = new();
    public List<string> RecentLogs { get; set; } = new();
}