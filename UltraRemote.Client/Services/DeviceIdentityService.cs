using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using UltraRemote.Core.Models;

namespace UltraRemote.Client.Services;

public sealed record StoredIdentity(
    string DeviceId,
    string DeviceSecretToken,
    string MachineFingerprint,
    string EncryptedPasswordHint,
    bool RequireApproval,
    bool AllowUnattended);

public sealed class DeviceIdentityService
{
    private readonly string _identityPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SCANiDRemoteSupport",
        "identity.dpapi");

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public StoredIdentity? Current { get; private set; }

    public string GetMachineFingerprint()
    {
        string machineGuid = "";
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            machineGuid = key?.GetValue("MachineGuid")?.ToString() ?? "";
        }
        catch
        {
        }

        string raw = $"{Environment.MachineName}|{Environment.UserName}|{machineGuid}|{Environment.ProcessorCount}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    }

    public StoredIdentity? LoadLocal()
    {
        if (!File.Exists(_identityPath))
        {
            return null;
        }

        try
        {
            byte[] protectedBytes = File.ReadAllBytes(_identityPath);
            byte[] plainBytes = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
            Current = JsonSerializer.Deserialize<StoredIdentity>(plainBytes);
            return Current;
        }
        catch
        {
            return null;
        }
    }

    public void SaveLocal(StoredIdentity identity)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_identityPath)!);
        byte[] plainBytes = JsonSerializer.SerializeToUtf8Bytes(identity);
        byte[] protectedBytes = ProtectedData.Protect(plainBytes, null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(_identityPath, protectedBytes);
        Current = identity;
    }

    public async Task<(StoredIdentity Identity, string Password, bool Recovered)> EnsureRegisteredAsync(
        string serverBaseUrl,
        string? initialPassword = null,
        bool requireApproval = true,
        bool allowUnattended = false,
        CancellationToken ct = default)
    {
        var local = LoadLocal();
        string fingerprint = GetMachineFingerprint();
        string password = !string.IsNullOrWhiteSpace(initialPassword)
            ? initialPassword
            : !string.IsNullOrWhiteSpace(local?.EncryptedPasswordHint)
                ? local.EncryptedPasswordHint
                : GenerateSecurePassword();

        var req = new RegisterDeviceRequest(
            fingerprint,
            local?.DeviceId,
            password,
            local?.RequireApproval ?? requireApproval,
            local?.AllowUnattended ?? allowUnattended);

        var baseUri = serverBaseUrl.TrimEnd('/');
        using var resp = await _http.PostAsJsonAsync($"{baseUri}/api/devices/register", req, ct);
        resp.EnsureSuccessStatusCode();

        var reg = await resp.Content.ReadFromJsonAsync<RegisterDeviceResponse>(cancellationToken: ct)
            ?? throw new InvalidOperationException("Empty registration response from server.");

        var updated = new StoredIdentity(
            reg.DeviceId,
            reg.DeviceSecretToken,
            fingerprint,
            password,
            local?.RequireApproval ?? requireApproval,
            local?.AllowUnattended ?? allowUnattended);

        SaveLocal(updated);
        return (updated, password, reg.RecoveredExisting);
    }

    public async Task ChangePasswordAsync(
        string serverBaseUrl,
        string newPassword,
        bool isTemporary = false,
        int? tempMinutes = null,
        CancellationToken ct = default)
    {
        if (Current is null)
        {
            throw new InvalidOperationException("Device is not registered yet.");
        }

        var baseUri = serverBaseUrl.TrimEnd('/');
        var req = new ChangePasswordRequest(
            Current.DeviceId,
            Current.DeviceSecretToken,
            Current.EncryptedPasswordHint,
            newPassword,
            isTemporary,
            tempMinutes);

        using var resp = await _http.PostAsJsonAsync($"{baseUri}/api/devices/{Current.DeviceId}/password", req, ct);
        resp.EnsureSuccessStatusCode();

        if (!isTemporary)
        {
            SaveLocal(Current with { EncryptedPasswordHint = newPassword });
        }
    }

    public async Task<List<IceServerDto>> GetIceServersAsync(string serverBaseUrl, CancellationToken ct = default)
    {
        var baseUri = serverBaseUrl.TrimEnd('/');
        return await _http.GetFromJsonAsync<List<IceServerDto>>($"{baseUri}/api/ice-servers", ct) ?? [];
    }

    public async Task<List<DeviceAuditEntryDto>> GetAuditLogsAsync(string serverBaseUrl, CancellationToken ct = default)
    {
        if (Current is null) return [];
        var baseUri = serverBaseUrl.TrimEnd('/');
        return await _http.GetFromJsonAsync<List<DeviceAuditEntryDto>>($"{baseUri}/api/devices/{Current.DeviceId}/audit", ct) ?? [];
    }

    public async Task<List<TrustedDeviceDto>> GetTrustedDevicesAsync(string serverBaseUrl, CancellationToken ct = default)
    {
        if (Current is null) return [];
        var baseUri = serverBaseUrl.TrimEnd('/');
        return await _http.GetFromJsonAsync<List<TrustedDeviceDto>>($"{baseUri}/api/devices/{Current.DeviceId}/trusted", ct) ?? [];
    }

    public async Task RevokeTrustedDeviceAsync(string serverBaseUrl, string controllerDeviceId, CancellationToken ct = default)
    {
        if (Current is null) return;
        var baseUri = serverBaseUrl.TrimEnd('/');
        using var resp = await _http.PostAsync(
            $"{baseUri}/api/devices/{Current.DeviceId}/trusted/revoke?controllerDeviceId={Uri.EscapeDataString(controllerDeviceId)}",
            null,
            ct);
        resp.EnsureSuccessStatusCode();
    }

    public static string GenerateSecurePassword(int length = 8)
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghjkmnpqrstuvwxyz23456789";
        Span<char> result = stackalloc char[length];
        for (int i = 0; i < length; i++)
        {
            result[i] = chars[RandomNumberGenerator.GetInt32(chars.Length)];
        }
        return new string(result);
    }
}
