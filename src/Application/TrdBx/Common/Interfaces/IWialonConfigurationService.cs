using CleanArchitecture.Blazor.Domain;

namespace CleanArchitecture.Blazor.Application.Common.Interfaces;

/// <summary>
/// Service for managing Wialon configuration at runtime.
/// </summary>
public interface IWialonConfigurationService
{
    Task<WialonConfigurationDto> GetConfigurationAsync(CancellationToken cancellationToken = default);

    Task<WialonConfigurationUpdateResult> UpdateConfigurationAsync(
        WialonConfigurationDto configuration,
        CancellationToken cancellationToken = default);

    Task<WialonTokenValidationResult> ValidateTokenAsync(
        string baseUrl,
        string token,
        CancellationToken cancellationToken = default);

    Task<WialonHealthStatus> GetHealthStatusAsync(CancellationToken cancellationToken = default);

    Task<WialonConfigurationUpdateResult> ReconnectAsync(CancellationToken cancellationToken = default);

    Task<string?> RetrieveTokenAsync(
        string baseUrl,
        string username,
        string password,
        CancellationToken cancellationToken = default);
}