using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SandFactory.Shared;

namespace SandFactory.UI.Network;

public class RemoteControlServer : IDisposable
{
    private sealed class ClientConnection : IDisposable
    {
        public string Id { get; }
        public string DisplayName { get; set; }
        public TcpClient Tcp { get; }
        public StreamWriter Writer { get; }
        public StreamReader Reader { get; }
        public SemaphoreSlim WriteLock { get; } = new(1, 1);

        public ClientConnection(string id, TcpClient tcp)
        {
            Id = id;
            DisplayName = id;
            Tcp = tcp;
            var stream = tcp.GetStream();
            var utf8NoBom = new UTF8Encoding(false);
            Reader = new StreamReader(stream, utf8NoBom);
            Writer = new StreamWriter(stream, utf8NoBom) { AutoFlush = true };
        }

        public void Dispose()
        {
            try { Reader.Dispose(); } catch { }
            try { Writer.Dispose(); } catch { }
            try { Tcp.Dispose(); } catch { }
            WriteLock.Dispose();
        }
    }

    private readonly Func<FactoryStateDto> _stateProvider;
    private readonly int _port;
    private readonly ConcurrentDictionary<string, ClientConnection> _clients = new();
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;
    private bool _disposed;

    public string EndpointText => $"127.0.0.1:{_port}";
    public int ConnectedCount => _clients.Count;

    public event Action<RemoteCommandMessage>? CommandReceived;
    public event Action<int>? ClientsCountChanged;
    public event Action<string>? ServerLog;

    public RemoteControlServer(int port, Func<FactoryStateDto> stateProvider)
    {
        _port = port;
        _stateProvider = stateProvider;
    }

    public void Start()
    {
        // Для работы по локальной сети между разными ПК замени IPAddress.Loopback на IPAddress.Any
        _listener = new TcpListener(IPAddress.Loopback, _port);
        _listener.Start();
        ServerLog?.Invoke($"[Сеть] TCP-сервер управления запущен на {EndpointText}. Ожидание клиентов...");
        _ = AcceptLoopAsync(_cts.Token);
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && _listener != null)
        {
            try
            {
                var tcp = await _listener.AcceptTcpClientAsync(token);
                var id = $"Client-{Guid.NewGuid():N}"[..12];
                var conn = new ClientConnection(id, tcp);

                _clients[id] = conn;
                ClientsCountChanged?.Invoke(_clients.Count);
                ServerLog?.Invoke($"[Сеть] Подключился удалённый пульт ({id}). Всего клиентов: {_clients.Count}.");

                // Отправляем новичку мгновенный снимок текущего состояния завода
                var initialJson = JsonSerializer.Serialize(_stateProvider());
                _ = SendLineSafeAsync(conn, initialJson);

                _ = HandleClientAsync(conn, token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                    ServerLog?.Invoke($"[Сеть] Ошибка приёма клиента: {ex.Message}");
            }
        }
    }

    private async Task HandleClientAsync(ClientConnection conn, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var line = await conn.Reader.ReadLineAsync(token);
                if (line == null) break;

                var command = JsonSerializer.Deserialize<RemoteCommandMessage>(line);
                if (command != null)
                {
                    if (!string.IsNullOrWhiteSpace(command.ClientName))
                        conn.DisplayName = command.ClientName;

                    CommandReceived?.Invoke(command);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (Exception ex)
        {
            ServerLog?.Invoke($"[Сеть] Ошибка чтения от {conn.DisplayName}: {ex.Message}");
        }
        finally
        {
            RemoveClient(conn.Id, conn.DisplayName);
        }
    }

    public void BroadcastState(FactoryStateDto state)
    {
        if (_disposed || _clients.IsEmpty) return;

        var json = JsonSerializer.Serialize(state);
        foreach (var conn in _clients.Values)
        {
            _ = SendLineSafeAsync(conn, json);
        }
    }

    private async Task SendLineSafeAsync(ClientConnection conn, string jsonLine)
    {
        bool entered = false;
        try
        {
            await conn.WriteLock.WaitAsync(_cts.Token);
            entered = true;
            await conn.Writer.WriteLineAsync(jsonLine);
        }
        catch
        {
            RemoveClient(conn.Id, conn.DisplayName);
        }
        finally
        {
            if (entered)
            {
                try { conn.WriteLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private void RemoveClient(string id, string displayName)
    {
        if (_clients.TryRemove(id, out var removed))
        {
            removed.Dispose();
            ClientsCountChanged?.Invoke(_clients.Count);
            if (!_disposed)
                ServerLog?.Invoke($"[Сеть] Отключился пульт «{displayName}». Осталось клиентов: {_clients.Count}.");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _cts.Cancel();
        try { _listener?.Stop(); } catch { }

        foreach (var pair in _clients)
        {
            if (_clients.TryRemove(pair.Key, out var conn))
                conn.Dispose();
        }

        _cts.Dispose();
        GC.SuppressFinalize(this);
    }
}