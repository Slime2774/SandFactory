using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SandFactory.Shared;

namespace SandFactory.Client.Network;

public class RemoteControlClient : IDisposable
{
    private TcpClient? _tcp;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private CancellationTokenSource? _cts;

    public bool IsConnected => _tcp?.Connected == true;

    public event Action<FactoryStateDto>? StateReceived;
    public event Action<string>? Disconnected;

    public async Task ConnectAsync(string host, int port)
    {
        Disconnect();

        _cts = new CancellationTokenSource();
        _tcp = new TcpClient();
        await _tcp.ConnectAsync(host, port, _cts.Token);

        var stream = _tcp.GetStream();
        var utf8NoBom = new UTF8Encoding(false);
        _reader = new StreamReader(stream, utf8NoBom);
        _writer = new StreamWriter(stream, utf8NoBom) { AutoFlush = true };

        _ = ReceiveLoopAsync(_cts.Token);
    }

    private async Task ReceiveLoopAsync(CancellationToken token)
    {
        string reason = "Соединение закрыто";
        try
        {
            while (!token.IsCancellationRequested && _reader != null)
            {
                var line = await _reader.ReadLineAsync(token);
                if (line == null) break;

                var state = JsonSerializer.Deserialize<FactoryStateDto>(line);
                if (state != null)
                    StateReceived?.Invoke(state);
            }
        }
        catch (OperationCanceledException)
        {
            reason = "Отключено пользователем";
        }
        catch (Exception ex)
        {
            reason = $"Потеряна связь: {ex.Message}";
        }
        finally
        {
            CleanupSockets();
            Disconnected?.Invoke(reason);
        }
    }

    public async Task SendCommandAsync(RemoteCommandMessage command)
    {
        if (!IsConnected || _writer == null || _cts == null) return;

        bool entered = false;
        try
        {
            var json = JsonSerializer.Serialize(command);
            await _writeLock.WaitAsync(_cts.Token);
            entered = true;
            await _writer.WriteLineAsync(json);
        }
        catch
        {
            // При ошибке сокет закроет ReceiveLoopAsync
        }
        finally
        {
            if (entered)
            {
                try { _writeLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    public void Disconnect()
    {
        _cts?.Cancel();
        CleanupSockets();
    }

    private void CleanupSockets()
    {
        try { _reader?.Dispose(); } catch { }
        try { _writer?.Dispose(); } catch { }
        try { _tcp?.Dispose(); } catch { }
        _reader = null;
        _writer = null;
        _tcp = null;
    }

    public void Dispose()
    {
        Disconnect();
        _cts?.Dispose();
        _writeLock.Dispose();
        GC.SuppressFinalize(this);
    }
}