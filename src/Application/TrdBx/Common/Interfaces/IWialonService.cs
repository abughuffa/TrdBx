using CleanArchitecture.Blazor.Domain;

namespace CleanArchitecture.Blazor.Application.Common.Interfaces;

public interface IWialonService
{
    // ========== EVENTS ==========
    event EventHandler<WialonSessionEventArgs>? SessionStatusChanged;
    event EventHandler<WialonSessionEventArgs>? SessionExpired;
    event EventHandler<WialonSessionEventArgs>? TokenExpiring;

    // ========== SESSION MANAGEMENT ==========
    Task<WialonLoginResult> LoginAsync(CancellationToken cancellationToken = default);
    Task<bool> LogoutAsync(CancellationToken cancellationToken = default);
    Task<string?> RetrieveTokenAsync(string username, string password, CancellationToken cancellationToken = default);
    Task<string?> GetSessionIdAsync();
    Task<bool> IsSessionValidAsync();
    Task<bool> EnsureSessionAsync(CancellationToken cancellationToken = default);
    Task<WialonHealthStatus> GetHealthStatusAsync();
    Task<bool> UpdateTokenAsync(string newToken, CancellationToken cancellationToken = default);
    Task<bool> ValidateCurrentTokenAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies new BaseUrl and/or token, recreating the internal HttpClient
    /// if the URL changed, then re-logging in. This is the live-apply path
    /// used by IWialonConfigurationService.
    /// </summary>
    Task<bool> UpdateConfigurationAsync(
        string baseUrl,
        string token,
        CancellationToken cancellationToken = default);

    // ========== RESOURCE MANAGEMENT ==========
    Task<WialonResponse?> CreateResource(int creatorId, string name, string dataFlags, bool skipCreatorCheck, CancellationToken cancellationToken = default);
    Task<WialonResponse?> CreateAccount(int itemId, string plan, CancellationToken cancellationToken = default);

    // ========== UNIT MANAGEMENT ==========
    Task<WialonResponse?> CreateUnitGroup(int creatorId, string name, string dataFlags, CancellationToken cancellationToken = default);
    Task<WialonResponse?> CreateUser(int creatorId, string name, string password, string dataFlags, CancellationToken cancellationToken = default);
    Task<WialonResponse?> CreateUnit(int creatorId, string name, int hwTypeId, string dataFlags, CancellationToken cancellationToken = default);
    Task<WialonResponse?> ActivateUnit(int itemId, string active, CancellationToken cancellationToken = default);
    Task<WialonResponse?> DeleteItem(int itemId, CancellationToken cancellationToken = default);
    Task<WialonResponse?> UpdateUnitDeviceTypeUniqueId(int itemId, int deviceTypeId, string uniqueId, CancellationToken cancellationToken = default);
    Task<WialonResponse?> UpdateHardwareParameters(string hwId, string action, CancellationToken cancellationToken = default);
    Task<WialonResponse?> UpdateUnitPhoneNumber(int itemId, string phoneNumber, CancellationToken cancellationToken = default);
    Task<WialonResponse?> UpdateUnitAccessPassword(int itemId, string accessPassword, CancellationToken cancellationToken = default);
    Task<WialonResponse?> AddRemoveUnitToUnitGroup(int itemId, int[] units, CancellationToken cancellationToken = default);
}