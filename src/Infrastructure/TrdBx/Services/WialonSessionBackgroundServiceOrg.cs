using CleanArchitecture.Blazor.Application.Common.Interfaces;
using CleanArchitecture.Blazor.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CleanArchitecture.Blazor.Infrastructure.Services;

public class WialonSessionBackgroundService : BackgroundService
{
    private readonly IWialonService _sessionService;
    private readonly ILogger<WialonSessionBackgroundService> _logger;
    private readonly SemaphoreSlim _startupLock = new(1, 1);
    private bool _isStarted;
    private bool _disposed;

    private EventHandler<WialonSessionEventArgs>? _statusHandler;
    private EventHandler<WialonSessionEventArgs>? _expiredHandler;
    private EventHandler<WialonSessionEventArgs>? _tokenExpiringHandler;

    public WialonSessionBackgroundService(
        IWialonService sessionService,
        ILogger<WialonSessionBackgroundService> logger)
    {
        _sessionService = sessionService ?? throw new ArgumentNullException(nameof(sessionService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Wialon Session Background Service starting");

        _statusHandler = (_, e) => _logger.LogInformation(
            "Session status changed: Active={IsActive}, ID={SessionId}, Message={Message}, Time={Timestamp}",
            e.IsActive, e.SessionId ?? "null", e.Message, e.Timestamp);

        _expiredHandler = (_, e) => _logger.LogWarning(
            "Session expired at {Timestamp}: {Message}", e.Timestamp, e.Message);

        _tokenExpiringHandler = (_, e) => _logger.LogError(
            "Token expiring at {Timestamp}: {Message}", e.Timestamp, e.Message);

        _sessionService.SessionStatusChanged += _statusHandler;
        _sessionService.SessionExpired += _expiredHandler;
        _sessionService.TokenExpiring += _tokenExpiringHandler;

        try
        {
            await _startupLock.WaitAsync(stoppingToken);
            try
            {
                if (!_isStarted)
                {
                    await InitializeSessionWithRetryAsync(stoppingToken);
                    _isStarted = true;
                }
            }
            finally
            {
                _startupLock.Release();
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
                    if (!await _sessionService.IsSessionValidAsync())
                    {
                        _logger.LogWarning("Session health check failed, attempting reconnect");
                        await _sessionService.EnsureSessionAsync(stoppingToken);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error in session health monitoring loop");
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
            }
        }
        finally
        {
            if (_statusHandler != null) _sessionService.SessionStatusChanged -= _statusHandler;
            if (_expiredHandler != null) _sessionService.SessionExpired -= _expiredHandler;
            if (_tokenExpiringHandler != null) _sessionService.TokenExpiring -= _tokenExpiringHandler;

            _logger.LogInformation("Wialon Session Background Service stopping");

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await _sessionService.LogoutAsync(cts.Token);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error during logout on service stop");
            }
        }
    }

    private async Task InitializeSessionWithRetryAsync(CancellationToken stoppingToken)
    {
        const int maxRetries = 5;
        var retryCount = 0;
        var baseDelay = TimeSpan.FromSeconds(2);

        while (retryCount < maxRetries && !stoppingToken.IsCancellationRequested)
        {
            try
            {
                _logger.LogInformation("Initializing Wialon session (Attempt {Attempt}/{MaxRetries})",
                    retryCount + 1, maxRetries);

                var success = await _sessionService.EnsureSessionAsync(stoppingToken);
                if (success)
                {
                    _logger.LogInformation("Wialon session initialized successfully");
                    return;
                }

                retryCount++;
                if (retryCount < maxRetries)
                {
                    var delay = TimeSpan.FromMilliseconds(baseDelay.TotalMilliseconds * Math.Pow(2, retryCount - 1));
                    _logger.LogWarning("Failed to initialize session, retrying in {DelaySeconds:F1} seconds", delay.TotalSeconds);
                    await Task.Delay(delay, stoppingToken);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error initializing Wialon session (Attempt {Attempt})", retryCount + 1);
                retryCount++;
                if (retryCount < maxRetries && !stoppingToken.IsCancellationRequested)
                {
                    var delay = TimeSpan.FromMilliseconds(baseDelay.TotalMilliseconds * Math.Pow(2, retryCount - 1));
                    await Task.Delay(delay, stoppingToken);
                }
            }
        }

        if (!stoppingToken.IsCancellationRequested)
            _logger.LogError("Failed to initialize Wialon session after {MaxRetries} attempts", maxRetries);
    }

    public override void Dispose()
    {
        if (!_disposed)
        {
            _startupLock?.Dispose();
            _disposed = true;
        }
        base.Dispose();
    }
}