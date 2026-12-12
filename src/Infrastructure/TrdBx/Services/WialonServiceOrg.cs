using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CleanArchitecture.Blazor.Application.Common.Interfaces;
using CleanArchitecture.Blazor.Domain;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CleanArchitecture.Blazor.Infrastructure.Services;

public class WialonService : IWialonService, IDisposable
{
    // ========== FIELDS ==========
    private readonly IOptionsMonitor<WialonSessionConfig> _configMonitor;
    private readonly ILogger<WialonService> _logger;
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    // Mutable: recreated when BaseUrl changes.
    private HttpClient _httpClient;
    private WialonSessionConfig _config;

    // Session state
    private string? _sessionId;
    private Timer? _keepAliveTimer;
    private Timer? _healthCheckTimer;
    private bool _isSessionActive;
    private DateTime _lastActivity;
    private DateTime _sessionStartTime;
    private CancellationTokenSource? _cts;
    private bool _disposed;
    private string _currentToken;

    // Metrics
    private readonly List<WialonApiCall> _apiCalls = new();
    private int _totalApiCalls;
    private int _failedApiCalls;

    // Error codes
    private const int ERROR_SESSION_EXPIRED = 1;
    private const int ERROR_INVALID_SESSION = 6;
    private const int ERROR_TOKEN_EXPIRED = 7;
    private const int ERROR_ACCESS_DENIED = 3;
    private const int ERROR_INVALID_PARAMS = 4;

    // ========== EVENTS ==========
    public event EventHandler<WialonSessionEventArgs>? SessionStatusChanged;
    public event EventHandler<WialonSessionEventArgs>? SessionExpired;
    public event EventHandler<WialonSessionEventArgs>? TokenExpiring;

    // ========== CONSTRUCTOR ==========
    public WialonService(
        IOptionsMonitor<WialonSessionConfig> configMonitor,
        ILogger<WialonService> logger)
    {
        _configMonitor = configMonitor ?? throw new ArgumentNullException(nameof(configMonitor));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _config = _configMonitor.CurrentValue;
        _currentToken = _config.Token;

        _httpClient = BuildHttpClient(_config.BaseUrl);

        // React to config reload (token/url may have changed on disk)
        _configMonitor.OnChange(cfg =>
        {
            if (cfg is not null)
            {
                _config = cfg;
            }
        });
    }

    private static HttpClient BuildHttpClient(string baseUrl)
    {
        var client = new HttpClient
        {
            BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(30)
        };
        client.DefaultRequestHeaders.Add("User-Agent", "BlazorServer-WialonClient/1.0");
        return client;
    }

    // ========== SESSION MANAGEMENT ==========

    public async Task<WialonLoginResult> LoginAsync(CancellationToken cancellationToken = default)
    {
        await _semaphore.WaitAsync(cancellationToken);
        try
        {
            if (_isSessionActive)
            {
                _logger.LogInformation("Session already active, logging out first");
                await LogoutInternalAsync(cancellationToken);
            }
            return await PerformLoginAsync(cancellationToken);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private async Task<WialonLoginResult> PerformLoginAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Attempting Wialon login with token");
        var loginResult = new WialonLoginResult();

        try
        {
            var attemptCount = 0;
            var success = false;

            while (!success && attemptCount < _config.MaxRetryAttempts)
            {
                attemptCount++;
                try
                {
                    var tokenParam = Uri.EscapeDataString(_currentToken);
                    var url = $"wialon/ajax.html?svc=token/login&params={{\"token\":\"{tokenParam}\"}}";

                    _logger.LogDebug("Login attempt {Attempt} to {BaseUrl}", attemptCount, _config.BaseUrl);

                    var response = await _httpClient.GetAsync(url, cancellationToken);
                    response.EnsureSuccessStatusCode();

                    var content = await response.Content.ReadAsStringAsync(cancellationToken);
                    var loginResponse = JsonSerializer.Deserialize<WialonLoginResponse>(content);

                    if (loginResponse?.IsSuccess == true && !string.IsNullOrEmpty(loginResponse.SessionId))
                    {
                        _sessionId = loginResponse.SessionId;
                        _isSessionActive = true;
                        _lastActivity = DateTime.UtcNow;
                        _sessionStartTime = DateTime.UtcNow;

                        loginResult.Success = true;
                        loginResult.SessionId = loginResponse.SessionId;
                        loginResult.Host = loginResponse.Host;
                        loginResult.User = loginResponse.User;

                        StartKeepAlive();
                        StartHealthCheck();

                        OnSessionStatusChanged(new WialonSessionEventArgs
                        {
                            SessionId = _sessionId,
                            IsActive = true,
                            Message = "Login successful",
                            Timestamp = DateTime.UtcNow
                        });

                        _logger.LogInformation("Wialon login successful. Session ID: {SessionId}, User: {UserName}",
                            _sessionId, loginResponse.User?.Name);
                        success = true;
                    }
                    else
                    {
                        var errorMsg = $"Login failed - Error Code: {loginResponse?.ErrorCode}, Reason: {loginResponse?.ErrorReason}";
                        _logger.LogWarning(errorMsg);

                        if (loginResponse?.ErrorCode == ERROR_TOKEN_EXPIRED ||
                            loginResponse?.ErrorCode == ERROR_ACCESS_DENIED)
                        {
                            loginResult.ErrorMessage = $"Token is invalid or expired: {errorMsg}";
                            OnTokenExpiring(new WialonSessionEventArgs
                            {
                                SessionId = null,
                                IsActive = false,
                                Message = "Token has expired or is invalid. Please update your API token.",
                                Timestamp = DateTime.UtcNow
                            });
                            break;
                        }

                        if (attemptCount >= _config.MaxRetryAttempts)
                        {
                            loginResult.ErrorMessage = errorMsg;
                        }
                        else
                        {
                            var delay = _config.RetryDelayMilliseconds * attemptCount;
                            await Task.Delay(delay, cancellationToken);
                        }
                    }
                }
                catch (HttpRequestException ex)
                {
                    _logger.LogError(ex, "HTTP error during login attempt {Attempt}", attemptCount);
                    if (attemptCount >= _config.MaxRetryAttempts)
                        loginResult.ErrorMessage = $"Network error after {attemptCount} attempts: {ex.Message}";
                    else
                        await Task.Delay(_config.RetryDelayMilliseconds * attemptCount, cancellationToken);
                }
                catch (JsonException ex)
                {
                    _logger.LogError(ex, "JSON deserialization error during login");
                    loginResult.ErrorMessage = $"Invalid response format: {ex.Message}";
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            loginResult.ErrorMessage = "Login operation was cancelled";
            _logger.LogWarning("Login operation cancelled");
        }
        catch (Exception ex)
        {
            loginResult.ErrorMessage = $"Unexpected error during login: {ex.Message}";
            _logger.LogError(ex, "Unexpected error during login");
        }

        return loginResult;
    }

    public async Task<bool> LogoutAsync(CancellationToken cancellationToken = default)
    {
        await _semaphore.WaitAsync(cancellationToken);
        try
        {
            return await LogoutInternalAsync(cancellationToken);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private async Task<bool> LogoutInternalAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Logging out from Wialon session");
        try
        {
            StopKeepAlive();
            StopHealthCheck();

            if (!string.IsNullOrEmpty(_sessionId))
            {
                var url = $"wialon/ajax.html?svc=core/logout&sid={_sessionId}";
                var response = await _httpClient.GetAsync(url, cancellationToken);
                if (response.IsSuccessStatusCode)
                    _logger.LogInformation("Successfully logged out session: {SessionId}", _sessionId);
                else
                    _logger.LogWarning("Logout request failed with status: {StatusCode}", response.StatusCode);
            }

            _sessionId = null;
            _isSessionActive = false;

            OnSessionStatusChanged(new WialonSessionEventArgs
            {
                SessionId = null,
                IsActive = false,
                Message = "Logged out successfully",
                Timestamp = DateTime.UtcNow
            });

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during logout");
            return false;
        }
    }

    public async Task<string?> RetrieveTokenAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            return null;

        try
        {
            var loginPath = $"/login.html?client_id=TrdBx&access_type=-1&activation_time=0&duration=2592000&flags=1&user={Uri.EscapeDataString(username)}";

            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var client = new HttpClient(handler)
            {
                BaseAddress = new Uri(_config.BaseUrl.TrimEnd('/') + "/"),
                Timeout = TimeSpan.FromSeconds(30)
            };

            var form = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("password", password)
            });

            var response = await client.PostAsync(loginPath, form, cancellationToken);

            if (response.Headers.Location != null)
            {
                var parsed = QueryHelpers.ParseQuery(response.Headers.Location.Query);
                if (parsed.TryGetValue("access_token", out var tokenValues))
                {
                    var token = tokenValues.FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(token)) return token;
                }

                var abs = response.Headers.Location.IsAbsoluteUri
                    ? response.Headers.Location.AbsoluteUri
                    : new Uri(client.BaseAddress!, response.Headers.Location.ToString()).AbsoluteUri;

                var fragIndex = abs.IndexOf('#');
                if (fragIndex >= 0)
                {
                    var fragParsed = QueryHelpers.ParseQuery("?" + abs[(fragIndex + 1)..]);
                    if (fragParsed.TryGetValue("access_token", out var fragToken))
                        return fragToken.FirstOrDefault();
                }
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!string.IsNullOrEmpty(body))
            {
                var m = Regex.Match(body, "access_token=([^&\"']+)", RegexOptions.IgnoreCase);
                if (m.Success) return Uri.UnescapeDataString(m.Groups[1].Value);

                m = Regex.Match(body, "\"access_token\"\\s*:\\s*\"(?<tok>[^\"]+)\"", RegexOptions.IgnoreCase);
                if (m.Success) return m.Groups["tok"].Value;
            }

            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving token from CMS login endpoint");
            return null;
        }
    }

    public async Task<string?> GetSessionIdAsync()
    {
        await _semaphore.WaitAsync();
        try
        {
            return (_isSessionActive && !string.IsNullOrEmpty(_sessionId)) ? _sessionId : null;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task<bool> IsSessionValidAsync()
    {
        await _semaphore.WaitAsync();
        try
        {
            if (!_isSessionActive || string.IsNullOrEmpty(_sessionId))
            {
                _logger.LogDebug("Session invalid: Active={IsActive}, HasSessionId={HasSessionId}",
                    _isSessionActive, !string.IsNullOrEmpty(_sessionId));
                return false;
            }

            var inactivityTime = DateTime.UtcNow - _lastActivity;
            if (inactivityTime.TotalMinutes >= _config.SessionTimeoutMinutes)
            {
                _logger.LogWarning("Session inactive for {InactivityMinutes:F1} minutes (limit: {TimeoutMinutes})",
                    inactivityTime.TotalMinutes, _config.SessionTimeoutMinutes);
                return false;
            }

            var sessionAge = DateTime.UtcNow - _sessionStartTime;
            if (sessionAge.TotalHours >= 23)
            {
                _logger.LogWarning("Session age is {SessionAgeHours:F1} hours, approaching limit", sessionAge.TotalHours);
            }

            return true;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task<bool> EnsureSessionAsync(CancellationToken cancellationToken = default)
    {
        if (!await IsSessionValidAsync())
        {
            _logger.LogWarning("Session invalid or expired, attempting to reconnect");
            var loginResult = await LoginAsync(cancellationToken);
            return loginResult.Success;
        }
        _logger.LogDebug("Session is valid");
        return true;
    }

    public async Task<bool> UpdateTokenAsync(string newToken, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(newToken))
            throw new ArgumentException("Token cannot be empty", nameof(newToken));

        await _semaphore.WaitAsync(cancellationToken);
        try
        {
            _logger.LogInformation("Updating Wialon API token");
            _currentToken = newToken;

            if (_isSessionActive)
            {
                await LogoutInternalAsync(cancellationToken);
                var loginResult = await PerformLoginAsync(cancellationToken);
                return loginResult.Success;
            }
            return true;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    /// <summary>
    /// Applies new BaseUrl and/or token. Recreates the internal HttpClient
    /// when the BaseUrl changes (HttpClient.BaseAddress is immutable once
    /// a request has been made).
    /// </summary>
    public async Task<bool> UpdateConfigurationAsync(
        string baseUrl,
        string token,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new ArgumentException("BaseUrl cannot be empty", nameof(baseUrl));
        if (string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("Token cannot be empty", nameof(token));

        await _semaphore.WaitAsync(cancellationToken);
        try
        {
            var urlChanged = !string.Equals(
                _config.BaseUrl.TrimEnd('/'),
                baseUrl.TrimEnd('/'),
                StringComparison.OrdinalIgnoreCase);

            if (urlChanged)
            {
                _logger.LogInformation("Wialon BaseUrl changed from {Old} to {New}; recreating HttpClient",
                    _config.BaseUrl, baseUrl);

                // Tear down any active session before swapping the client.
                if (_isSessionActive)
                {
                    await LogoutInternalAsync(cancellationToken);
                }

                var old = _httpClient;
                _httpClient = BuildHttpClient(baseUrl);
                try { old.Dispose(); } catch { /* ignore */ }
            }

            _config = new WialonSessionConfig
            {
                BaseUrl = baseUrl.TrimEnd('/'),
                Token = token,
                KeepAliveIntervalMinutes = _config.KeepAliveIntervalMinutes,
                SessionTimeoutMinutes = _config.SessionTimeoutMinutes,
                MaxRetryAttempts = _config.MaxRetryAttempts,
                RetryDelayMilliseconds = _config.RetryDelayMilliseconds,
                AutoReconnect = _config.AutoReconnect,
                HealthCheckIntervalSeconds = _config.HealthCheckIntervalSeconds,
                TokenExpiryBufferMinutes = _config.TokenExpiryBufferMinutes
            };
            _currentToken = token;

            // Always re-login so the new URL/token is exercised.
            if (_isSessionActive)
            {
                await LogoutInternalAsync(cancellationToken);
            }
            var loginResult = await PerformLoginAsync(cancellationToken);
            return loginResult.Success;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task<bool> ValidateCurrentTokenAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var tokenParam = Uri.EscapeDataString(_currentToken);
            var url = $"wialon/ajax.html?svc=token/login&params={{\"token\":\"{tokenParam}\"}}";
            var response = await _httpClient.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode) return false;

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var loginResponse = JsonSerializer.Deserialize<WialonLoginResponse>(content);

            if (loginResponse?.IsSuccess == true && !string.IsNullOrEmpty(loginResponse.SessionId))
            {
                var logoutUrl = $"wialon/ajax.html?svc=core/logout&sid={loginResponse.SessionId}";
                await _httpClient.GetAsync(logoutUrl, cancellationToken);
                return true;
            }
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Token validation failed");
            return false;
        }
    }

    public async Task<WialonHealthStatus> GetHealthStatusAsync()
    {
        return new WialonHealthStatus
        {
            IsHealthy = _isSessionActive && await IsSessionValidAsync(),
            IsSessionActive = _isSessionActive,
            SessionId = _sessionId,
            LastActivity = _lastActivity,
            LastHealthCheck = DateTime.UtcNow,
            RecentApiCalls = _apiCalls.TakeLast(50).ToList(),
            TotalApiCalls = _totalApiCalls,
            FailedApiCalls = _failedApiCalls,
            SuccessRate = _totalApiCalls > 0
                ? (double)(_totalApiCalls - _failedApiCalls) / _totalApiCalls * 100
                : 100
        };
    }

    // ========== API REQUEST EXECUTION ==========

    private async Task<WialonResponse?> ExecuteRequestAsync(
        string serviceName,
        object? parameters = null,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var apiCall = new WialonApiCall { ServiceName = serviceName, Timestamp = DateTime.UtcNow };
        var attemptCount = 0;

        while (attemptCount < _config.MaxRetryAttempts)
        {
            attemptCount++;
            try
            {
                if (!await EnsureSessionAsync(cancellationToken))
                    throw new InvalidOperationException("Cannot establish valid session for API call");

                var sessionId = await GetSessionIdAsync();
                if (string.IsNullOrEmpty(sessionId))
                    throw new InvalidOperationException("No valid session available for API call");

                var paramsJson = parameters != null ? JsonSerializer.Serialize(parameters) : "{}";
                var url = $"wialon/ajax.html?svc={serviceName}&sid={sessionId}&params={Uri.EscapeDataString(paramsJson)}";

                _logger.LogDebug("Executing Wialon API call: {Service} (Attempt {Attempt})", serviceName, attemptCount);

                var response = await _httpClient.GetAsync(url, cancellationToken);
                response.EnsureSuccessStatusCode();

                var content = await response.Content.ReadAsStringAsync(cancellationToken);
                var result = JsonSerializer.Deserialize<WialonResponse>(content);

                if (result == null)
                    throw new InvalidOperationException($"Failed to deserialize response for service {serviceName}");

                if (result.ErrorCode == ERROR_SESSION_EXPIRED || result.ErrorCode == ERROR_INVALID_SESSION)
                {
                    _logger.LogWarning("Session error detected (Code: {ErrorCode}), invalidating session...", result.ErrorCode);
                    _isSessionActive = false;
                    _sessionId = null;

                    if (attemptCount < _config.MaxRetryAttempts)
                    {
                        _logger.LogInformation("Retrying after session invalidation (Attempt {Attempt}/{Max})",
                            attemptCount + 1, _config.MaxRetryAttempts);
                        continue;
                    }
                }

                if (result.ErrorCode == ERROR_TOKEN_EXPIRED)
                {
                    _logger.LogError("Token expired, need to update token");
                    OnTokenExpiring(new WialonSessionEventArgs
                    {
                        SessionId = sessionId,
                        IsActive = false,
                        Message = "API token has expired. Please update your token.",
                        Timestamp = DateTime.UtcNow
                    });
                    throw new WialonApiException(result.ErrorCode, "Token expired. Please update your API token.");
                }

                _lastActivity = DateTime.UtcNow;
                result.EnsureSuccess();

                stopwatch.Stop();
                apiCall.IsSuccess = true;
                apiCall.DurationMs = stopwatch.ElapsedMilliseconds;
                _totalApiCalls++;
                RecordApiCall(apiCall);

                _logger.LogDebug("API call {Service} completed in {Duration}ms", serviceName, stopwatch.ElapsedMilliseconds);
                return result;
            }
            catch (HttpRequestException ex) when (attemptCount < _config.MaxRetryAttempts)
            {
                stopwatch.Stop();
                _logger.LogWarning(ex, "HTTP request failed, attempt {Attempt} of {Max}", attemptCount, _config.MaxRetryAttempts);
                apiCall.IsSuccess = false;
                apiCall.ErrorCode = -1;
                apiCall.DurationMs = stopwatch.ElapsedMilliseconds;
                RecordApiCall(apiCall);
                await Task.Delay(_config.RetryDelayMilliseconds * attemptCount, cancellationToken);
                stopwatch.Restart();
            }
            catch (WialonApiException) when (attemptCount < _config.MaxRetryAttempts)
            {
                _logger.LogWarning("Wialon API error, attempt {Attempt} of {Max}", attemptCount, _config.MaxRetryAttempts);
                apiCall.IsSuccess = false;
                apiCall.DurationMs = stopwatch.ElapsedMilliseconds;
                RecordApiCall(apiCall);
                await Task.Delay(_config.RetryDelayMilliseconds * attemptCount, cancellationToken);
                stopwatch.Restart();
            }
        }

        apiCall.IsSuccess = false;
        _failedApiCalls++;
        RecordApiCall(apiCall);
        throw new WialonApiException(-1, $"Request failed after {_config.MaxRetryAttempts} attempts");
    }

    private void RecordApiCall(WialonApiCall apiCall)
    {
        lock (_apiCalls)
        {
            _apiCalls.Add(apiCall);
            while (_apiCalls.Count > 100) _apiCalls.RemoveAt(0);
        }
    }

    // ========== KEEP ALIVE & HEALTH CHECK ==========

    private async Task SendKeepAliveAsync()
    {
        try
        {
            if (!_isSessionActive || string.IsNullOrEmpty(_sessionId)) return;

            var url = $"wialon/ajax.html?svc=core/update_data_flags&sid={_sessionId}&params={{\"spec\":{{\"type\":\"user\"}},\"flags\":1}}";
            var response = await _httpClient.GetAsync(url);

            if (response.IsSuccessStatusCode)
            {
                _lastActivity = DateTime.UtcNow;
                _logger.LogTrace("Keep-alive sent successfully");
            }
            else
            {
                _logger.LogWarning("Keep-alive failed with status: {StatusCode}", response.StatusCode);
                await HandleSessionExpiry();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending keep-alive");
            await HandleSessionExpiry();
        }
    }

    private async Task PerformHealthCheckAsync()
    {
        try
        {
            var isValid = await IsSessionValidAsync();
            if (!isValid && _isSessionActive)
            {
                _logger.LogWarning("Health check failed - session invalid");
                await HandleSessionExpiry();
            }
            else if (isValid && _isSessionActive)
            {
                var sessionAge = DateTime.UtcNow - _sessionStartTime;
                if (sessionAge.TotalHours >= 23)
                    _logger.LogWarning("Session is old ({AgeHours:F1} hours), consider reconnecting", sessionAge.TotalHours);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Health check error");
        }
    }

    private async Task HandleSessionExpiry()
    {
        var oldSessionId = _sessionId;
        _isSessionActive = false;
        _sessionId = null;
        StopKeepAlive();

        OnSessionExpired(new WialonSessionEventArgs
        {
            SessionId = oldSessionId,
            IsActive = false,
            Message = "Session expired due to inactivity or connection error",
            Timestamp = DateTime.UtcNow
        });

        if (_config.AutoReconnect)
        {
            _logger.LogInformation("Auto-reconnect enabled, attempting to re-login");
            try
            {
                await Task.Delay(1000);
                await LoginAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Auto-reconnect failed");
            }
        }
    }

    private void StartKeepAlive()
    {
        StopKeepAlive();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        _keepAliveTimer = new Timer(
            async _ =>
            {
                if (!token.IsCancellationRequested)
                {
                    try { await SendKeepAliveAsync(); }
                    catch (Exception ex) { _logger.LogError(ex, "Keep-alive callback error"); }
                }
            },
            null,
            TimeSpan.FromMinutes(_config.KeepAliveIntervalMinutes),
            TimeSpan.FromMinutes(_config.KeepAliveIntervalMinutes));

        _logger.LogInformation("Keep-alive timer started with {Interval} minute interval", _config.KeepAliveIntervalMinutes);
    }

    private void StartHealthCheck()
    {
        StopHealthCheck();
        _healthCheckTimer = new Timer(
            async _ =>
            {
                try { await PerformHealthCheckAsync(); }
                catch (Exception ex) { _logger.LogError(ex, "Health check callback error"); }
            },
            null,
            TimeSpan.FromSeconds(_config.HealthCheckIntervalSeconds),
            TimeSpan.FromSeconds(_config.HealthCheckIntervalSeconds));

        _logger.LogDebug("Health check timer started with {Interval} second interval", _config.HealthCheckIntervalSeconds);
    }

    private void StopKeepAlive()
    {
        _keepAliveTimer?.Dispose();
        _keepAliveTimer = null;

        if (_cts != null)
        {
            _cts.Cancel();
            _cts.Dispose();
            _cts = null;
        }
    }

    private void StopHealthCheck()
    {
        _healthCheckTimer?.Dispose();
        _healthCheckTimer = null;
    }

    // ========== EVENTS ==========
    protected virtual void OnSessionStatusChanged(WialonSessionEventArgs e) => SessionStatusChanged?.Invoke(this, e);
    protected virtual void OnSessionExpired(WialonSessionEventArgs e) => SessionExpired?.Invoke(this, e);
    protected virtual void OnTokenExpiring(WialonSessionEventArgs e) => TokenExpiring?.Invoke(this, e);

    // ========== WIALON API METHODS ==========

    public Task<WialonResponse?> CreateResource(int creatorId, string name, string dataFlags, bool skipCreatorCheck, CancellationToken cancellationToken = default)
        => ExecuteRequestAsync("core/create_resource", new { creatorId, name, dataFlags, skipCreatorCheck = skipCreatorCheck ? 1 : 0 }, cancellationToken);

    public Task<WialonResponse?> CreateAccount(int itemId, string plan, CancellationToken cancellationToken = default)
        => ExecuteRequestAsync("account/create_account", new { itemId, plan }, cancellationToken);

    public Task<WialonResponse?> CreateUnitGroup(int creatorId, string name, string dataFlags, CancellationToken cancellationToken = default)
        => ExecuteRequestAsync("core/create_unit_group", new { creatorId, name, dataFlags }, cancellationToken);

    public Task<WialonResponse?> CreateUser(int creatorId, string name, string password, string dataFlags, CancellationToken cancellationToken = default)
        => ExecuteRequestAsync("core/create_user", new { creatorId, name, password, dataFlags }, cancellationToken);

    public Task<WialonResponse?> CreateUnit(int creatorId, string name, int hwTypeId, string dataFlags, CancellationToken cancellationToken = default)
        => ExecuteRequestAsync("core/create_unit", new { creatorId, name, hwTypeId, dataFlags }, cancellationToken);

    public Task<WialonResponse?> ActivateUnit(int itemId, string active, CancellationToken cancellationToken = default)
        => ExecuteRequestAsync("unit/set_active", new { itemId, active }, cancellationToken);

    public Task<WialonResponse?> DeleteItem(int itemId, CancellationToken cancellationToken = default)
        => ExecuteRequestAsync("item/delete_item", new { itemId }, cancellationToken);

    public Task<WialonResponse?> UpdateUnitDeviceTypeUniqueId(int itemId, int deviceTypeId, string uniqueId, CancellationToken cancellationToken = default)
        => ExecuteRequestAsync("unit/update_device_type", new { itemId, deviceTypeId, uniqueId }, cancellationToken);

    public Task<WialonResponse?> UpdateHardwareParameters(string hwId, string action, CancellationToken cancellationToken = default)
        => ExecuteRequestAsync("unit/update_hw_params", new { hwId, action }, cancellationToken);

    public Task<WialonResponse?> UpdateUnitPhoneNumber(int itemId, string phoneNumber, CancellationToken cancellationToken = default)
        => ExecuteRequestAsync("unit/update_phone", new { itemId, phoneNumber }, cancellationToken);

    public Task<WialonResponse?> UpdateUnitAccessPassword(int itemId, string accessPassword, CancellationToken cancellationToken = default)
        => ExecuteRequestAsync("unit/update_access_password", new { itemId, accessPassword }, cancellationToken);

    public Task<WialonResponse?> AddRemoveUnitToUnitGroup(int itemId, int[] units, CancellationToken cancellationToken = default)
        => ExecuteRequestAsync("unit_group/update_units", new { itemId, units }, cancellationToken);

    // ========== DISPOSAL ==========
    public void Dispose()
    {
        if (_disposed) return;

        StopKeepAlive();
        StopHealthCheck();

        if (_isSessionActive && !string.IsNullOrEmpty(_sessionId))
        {
            try
            {
                var url = $"wialon/ajax.html?svc=core/logout&sid={_sessionId}";
                _httpClient.GetAsync(url).Wait(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to logout during dispose");
            }
        }

        try { _httpClient?.Dispose(); } catch { /* ignore */ }
        _semaphore?.Dispose();
        _disposed = true;
    }
}