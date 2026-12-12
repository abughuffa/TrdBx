using System.ComponentModel.DataAnnotations;

namespace CleanArchitecture.Blazor.Domain;

/// <summary>
/// DTO for reading and updating Wialon configuration from the UI.
/// </summary>
public class WialonConfigurationDto
{
    [Required]
    [Url]
    public string BaseUrl { get; set; } = "https://cms.eagleeye.ly";

    [Required]
    public string Token { get; set; } = string.Empty;

    [Range(1, 60)]
    public int KeepAliveIntervalMinutes { get; set; } = 3;

    [Range(1, 60)]
    public int SessionTimeoutMinutes { get; set; } = 5;

    [Range(1, 10)]
    public int MaxRetryAttempts { get; set; } = 3;

    [Range(100, 30000)]
    public int RetryDelayMilliseconds { get; set; } = 1000;

    public bool AutoReconnect { get; set; } = true;

    [Range(10, 300)]
    public int HealthCheckIntervalSeconds { get; set; } = 30;

    [Range(1, 60)]
    public int TokenExpiryBufferMinutes { get; set; } = 5;
}

/// <summary>
/// Result of a configuration update operation.
/// </summary>
public class WialonConfigurationUpdateResult
{
    public bool Success { get; set; }
    public string? Message { get; set; }
    public WialonHealthStatus? HealthStatus { get; set; }
}

/// <summary>
/// Result of a token validation operation.
/// </summary>
public class WialonTokenValidationResult
{
    public bool IsValid { get; set; }
    public string? Message { get; set; }
    public WialonUserInfo? User { get; set; }
}