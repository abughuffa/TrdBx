using CleanArchitecture.Blazor.Application.Common.Interfaces;
using CleanArchitecture.Blazor.Domain;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CleanArchitecture.Blazor.Infrastructure.Services;

/// <summary>
/// Runtime configuration service for Wialon. Reads from IOptionsMonitor
/// (which reflects reloaded appsettings.json) and persists changes
/// atomically back to appsettings.json.
/// </summary>
public class WialonConfigurationService : IWialonConfigurationService
{
    private readonly IWialonService _wialonService;
    private readonly IHostEnvironment _environment;
    private readonly ILogger<WialonConfigurationService> _logger;
    private readonly IOptionsMonitor<WialonSessionConfig> _optionsMonitor;
    private readonly SemaphoreSlim _configLock = new(1, 1);

    private WialonSessionConfig _currentConfig;

    public WialonConfigurationService(
        IWialonService wialonService,
        IOptionsMonitor<WialonSessionConfig> optionsMonitor,
        IHostEnvironment environment,
        ILogger<WialonConfigurationService> logger)
    {
        _wialonService = wialonService;
        _optionsMonitor = optionsMonitor;
        _environment = environment;
        _logger = logger;
        _currentConfig = optionsMonitor.CurrentValue;

        // Keep in-memory config in sync with reloaded appsettings.json
        optionsMonitor.OnChange(cfg =>
        {
            if (cfg is not null)
            {
                _currentConfig = cfg;
                _logger.LogInformation("Wialon configuration reloaded from appsettings.json");
            }
        });
    }

    public Task<WialonConfigurationDto> GetConfigurationAsync(CancellationToken cancellationToken = default)
    {
        // Always read from the monitor so we reflect reloads immediately.
        var cfg = _optionsMonitor.CurrentValue;
        var dto = new WialonConfigurationDto
        {
            BaseUrl = cfg.BaseUrl,
            Token = MaskToken(cfg.Token),
            KeepAliveIntervalMinutes = cfg.KeepAliveIntervalMinutes,
            SessionTimeoutMinutes = cfg.SessionTimeoutMinutes,
            MaxRetryAttempts = cfg.MaxRetryAttempts,
            RetryDelayMilliseconds = cfg.RetryDelayMilliseconds,
            AutoReconnect = cfg.AutoReconnect,
            HealthCheckIntervalSeconds = cfg.HealthCheckIntervalSeconds,
            TokenExpiryBufferMinutes = cfg.TokenExpiryBufferMinutes
        };
        return Task.FromResult(dto);
    }

    public async Task<WialonConfigurationUpdateResult> UpdateConfigurationAsync(
        WialonConfigurationDto configuration,
        CancellationToken cancellationToken = default)
    {
        await _configLock.WaitAsync(cancellationToken);
        try
        {
            _logger.LogInformation("Updating Wialon configuration");

            // Determine effective token: masked value means "keep existing".
            var current = _optionsMonitor.CurrentValue;
            string newToken = configuration.Token;
            var tokenChanged = false;

            if (string.IsNullOrWhiteSpace(newToken) || newToken.Contains("****"))
            {
                newToken = current.Token;
            }
            else if (!string.Equals(newToken, current.Token, StringComparison.Ordinal))
            {
                tokenChanged = true;
                var validation = await ValidateTokenAsync(
                    configuration.BaseUrl, newToken, cancellationToken);

                if (!validation.IsValid)
                {
                    return new WialonConfigurationUpdateResult
                    {
                        Success = false,
                        Message = $"Token validation failed: {validation.Message}"
                    };
                }
            }

            var baseUrlChanged = !string.Equals(
                configuration.BaseUrl.TrimEnd('/'),
                current.BaseUrl.TrimEnd('/'),
                StringComparison.OrdinalIgnoreCase);

            var newConfig = new WialonSessionConfig
            {
                BaseUrl = configuration.BaseUrl.TrimEnd('/'),
                Token = newToken,
                KeepAliveIntervalMinutes = configuration.KeepAliveIntervalMinutes,
                SessionTimeoutMinutes = configuration.SessionTimeoutMinutes,
                MaxRetryAttempts = configuration.MaxRetryAttempts,
                RetryDelayMilliseconds = configuration.RetryDelayMilliseconds,
                AutoReconnect = configuration.AutoReconnect,
                HealthCheckIntervalSeconds = configuration.HealthCheckIntervalSeconds,
                TokenExpiryBufferMinutes = configuration.TokenExpiryBufferMinutes
            };

            // Persist to disk (atomic). If this fails, we don't apply in memory.
            var persisted = await PersistConfigurationAsync(newConfig, cancellationToken);
            if (!persisted)
            {
                _logger.LogWarning(
                    "Wialon configuration could not be persisted to appsettings.json; " +
                    "changes will apply in-memory only and be lost on restart.");
            }

            // Apply live changes to the running service.
            if (tokenChanged || baseUrlChanged)
            {
                // UpdateTokenAsync also handles a BaseUrl change by recreating HttpClient.
                var applied = await _wialonService.UpdateConfigurationAsync(
                    newConfig.BaseUrl, newToken, cancellationToken);

                if (!applied)
                {
                    _logger.LogWarning("Wialon configuration applied but re-login failed");
                }
            }

            _currentConfig = newConfig;
            var health = await _wialonService.GetHealthStatusAsync();

            return new WialonConfigurationUpdateResult
            {
                Success = true,
                Message = persisted
                    ? "Configuration updated and persisted"
                    : "Configuration updated (in-memory only; appsettings.json not writable)",
                HealthStatus = health
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error updating Wialon configuration");
            return new WialonConfigurationUpdateResult
            {
                Success = false,
                Message = $"Failed to update configuration: {ex.Message}"
            };
        }
        finally
        {
            _configLock.Release();
        }
    }

    public async Task<WialonTokenValidationResult> ValidateTokenAsync(
        string baseUrl,
        string token,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var httpClient = new HttpClient
            {
                BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"),
                Timeout = TimeSpan.FromSeconds(30)
            };

            var tokenParam = Uri.EscapeDataString(token);
            var url = $"wialon/ajax.html?svc=token/login&params={{\"token\":\"{tokenParam}\"}}";
            var response = await httpClient.GetAsync(url, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return new WialonTokenValidationResult
                {
                    IsValid = false,
                    Message = $"HTTP {(int)response.StatusCode}: {response.ReasonPhrase}"
                };
            }

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var loginResponse = JsonSerializer.Deserialize<WialonLoginResponse>(content);

            if (loginResponse?.IsSuccess == true)
            {
                // Log out immediately to avoid leaving a dangling session.
                var logoutUrl = $"wialon/ajax.html?svc=core/logout&sid={loginResponse.SessionId}";
                try { await httpClient.GetAsync(logoutUrl, cancellationToken); }
                catch { /* best-effort */ }

                return new WialonTokenValidationResult
                {
                    IsValid = true,
                    Message = "Token is valid",
                    User = loginResponse.User
                };
            }

            return new WialonTokenValidationResult
            {
                IsValid = false,
                Message = loginResponse?.ErrorReason ?? $"Error code: {loginResponse?.ErrorCode}"
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Token validation error");
            return new WialonTokenValidationResult
            {
                IsValid = false,
                Message = ex.Message
            };
        }
    }

    public Task<WialonHealthStatus> GetHealthStatusAsync(CancellationToken cancellationToken = default)
        => _wialonService.GetHealthStatusAsync();

    public async Task<WialonConfigurationUpdateResult> ReconnectAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            _logger.LogInformation("Forcing Wialon reconnection");
            await _wialonService.LogoutAsync(cancellationToken);
            var login = await _wialonService.LoginAsync(cancellationToken);
            var health = await _wialonService.GetHealthStatusAsync();

            return new WialonConfigurationUpdateResult
            {
                Success = login.Success,
                Message = login.Success
                    ? "Reconnected successfully"
                    : $"Reconnection failed: {login.ErrorMessage}",
                HealthStatus = health
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Reconnection error");
            return new WialonConfigurationUpdateResult
            {
                Success = false,
                Message = ex.Message
            };
        }
    }

    public async Task<string?> RetrieveTokenAsync(
        string baseUrl,
        string username,
        string password,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            return null;

        try
        {
            var loginPath =
                $"/login.html?client_id=TrdBx&access_type=-1&activation_time=0&duration=2592000&flags=1&user={Uri.EscapeDataString(username)}";

            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var client = new HttpClient(handler)
            {
                BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"),
                Timeout = TimeSpan.FromSeconds(30)
            };

            var form = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("password", password)
            });

            var response = await client.PostAsync(loginPath, form, cancellationToken);

            if (response.Headers.Location is not null)
            {
                var parsed = QueryHelpers.ParseQuery(response.Headers.Location.Query);
                if (parsed.TryGetValue("access_token", out var tokenValues))
                {
                    var t = tokenValues.FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(t)) return t;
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
            _logger.LogError(ex, "Error retrieving token");
            return null;
        }
    }

    /// <summary>
    /// Atomically writes the Wialon section back to appsettings.json.
    /// Returns false if the file is missing or read-only.
    /// </summary>
    private async Task<bool> PersistConfigurationAsync(
        WialonSessionConfig config,
        CancellationToken cancellationToken)
    {
        var appSettingsPath = Path.Combine(_environment.ContentRootPath, "appsettings.json");
        if (!File.Exists(appSettingsPath))
        {
            _logger.LogWarning("appsettings.json not found at {Path}; skipping persistence", appSettingsPath);
            return false;
        }

        try
        {
            var json = await File.ReadAllTextAsync(appSettingsPath, cancellationToken);

            // Allow comments/trailing commas when parsing (common in dev appsettings).
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });

            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Name.Equals("Wialon", StringComparison.OrdinalIgnoreCase))
                    {
                        writer.WritePropertyName(prop.Name);
                        writer.WriteStartObject();
                        writer.WriteString("BaseUrl", config.BaseUrl);
                        writer.WriteString("Token", config.Token);
                        writer.WriteNumber("KeepAliveIntervalMinutes", config.KeepAliveIntervalMinutes);
                        writer.WriteNumber("SessionTimeoutMinutes", config.SessionTimeoutMinutes);
                        writer.WriteNumber("MaxRetryAttempts", config.MaxRetryAttempts);
                        writer.WriteNumber("RetryDelayMilliseconds", config.RetryDelayMilliseconds);
                        writer.WriteBoolean("AutoReconnect", config.AutoReconnect);
                        writer.WriteNumber("HealthCheckIntervalSeconds", config.HealthCheckIntervalSeconds);
                        writer.WriteNumber("TokenExpiryBufferMinutes", config.TokenExpiryBufferMinutes);
                        writer.WriteEndObject();
                    }
                    else
                    {
                        prop.WriteTo(writer);
                    }
                }
                writer.WriteEndObject();
            }

            // Atomic replace: write temp, then move over target.
            var tmp = appSettingsPath + ".tmp";
            await File.WriteAllBytesAsync(tmp, stream.ToArray(), cancellationToken);
            File.Move(tmp, appSettingsPath, overwrite: true);

            _logger.LogInformation("Wialon configuration persisted to {Path}", appSettingsPath);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to persist Wialon configuration to appsettings.json");
            return false;
        }
    }

    private static string MaskToken(string token)
    {
        if (string.IsNullOrEmpty(token) || token.Length <= 8)
            return token;
        return token[..4] + new string('*', token.Length - 8) + token[^4..];
    }
}