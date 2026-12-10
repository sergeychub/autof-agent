using WorkstationAgent.Configuration;
using WorkstationAgent.Infrastructure;
using WorkstationAgent.Models;

namespace WorkstationAgent.Services;

internal sealed class PosTerminalService
{
    private readonly AgentSettings _settings;
    private readonly FileLogger _logger;
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private readonly object _activeOperationSync = new();
    private PrivatBankPosTerminalClient? _activeClient;
    private string? _activeRequestId;

    public PosTerminalService(AgentSettings settings, FileLogger logger)
    {
        _settings = settings;
        _logger = logger;
    }

    public async Task<PosTerminalPurchaseResult> TestConnectionAsync(CancellationToken cancellationToken)
    {
        var client = CreateClient();
        return await client.PingAsync(Guid.NewGuid().ToString("N"), cancellationToken);
    }

    public async Task<PosTerminalPurchaseResult> PurchaseAsync(PosTerminalPurchaseRequest request, CancellationToken cancellationToken)
    {
        if (!_settings.PosTerminal.Enabled)
        {
            return Error(request.RequestId, "POS terminal integration is disabled.");
        }

        if (!await _operationLock.WaitAsync(0, cancellationToken))
        {
            return Error(request.RequestId, "POS terminal is busy.");
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _settings.PosTerminal.TimeoutSeconds + 5)));
            var client = CreateClient();
            lock (_activeOperationSync)
            {
                _activeClient = client;
                _activeRequestId = request.RequestId;
            }

            return await client.PurchaseAsync(request, timeoutCts.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            return new PosTerminalPurchaseResult
            {
                RequestId = request.RequestId,
                Status = "timeout",
                Message = "POS terminal timeout."
            };
        }
        catch (Exception ex)
        {
            _logger.Error("POS terminal purchase failed.", ex);
            return Error(request.RequestId, ex.Message);
        }
        finally
        {
            lock (_activeOperationSync)
            {
                if (string.Equals(_activeRequestId, request.RequestId, StringComparison.Ordinal))
                {
                    _activeClient = null;
                    _activeRequestId = null;
                }
            }
            _operationLock.Release();
        }
    }

    public async Task<bool> CancelAsync(string requestId, CancellationToken cancellationToken)
    {
        PrivatBankPosTerminalClient? client;
        lock (_activeOperationSync)
        {
            client = string.Equals(_activeRequestId, requestId, StringComparison.Ordinal) ? _activeClient : null;
        }

        if (client is null)
        {
            return false;
        }

        using var sendTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        sendTimeout.CancelAfter(TimeSpan.FromSeconds(6));
        return await client.InterruptAsync(sendTimeout.Token);
    }

    private PrivatBankPosTerminalClient CreateClient()
    {
        return new PrivatBankPosTerminalClient(_settings.PosTerminal, _logger);
    }

    private static PosTerminalPurchaseResult Error(string requestId, string message)
    {
        return new PosTerminalPurchaseResult
        {
            RequestId = requestId,
            Status = "error",
            Message = message
        };
    }
}
