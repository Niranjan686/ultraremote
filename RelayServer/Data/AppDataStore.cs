using System.Text.Json;

namespace RelayServer.Data;

public sealed class StoreState
{
    public List<DeviceEntity> Devices { get; set; } = [];
    public List<TrustedDeviceEntity> TrustedDevices { get; set; } = [];
    public List<ConnectionSessionEntity> ConnectionSessions { get; set; } = [];
    public List<AuditLogEntity> AuditLogs { get; set; } = [];
    public List<ChatMessageEntity> ChatMessages { get; set; } = [];
}

/// <summary>
/// Thread-safe, application-level JSON file store (zero external database dependencies).
/// </summary>
public sealed class AppDataStore
{
    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = false };
    private StoreState _state;

    public AppDataStore(IConfiguration config)
    {
        _filePath = Environment.GetEnvironmentVariable("DATA_FILE_PATH")
            ?? config["DataFilePath"]
            ?? Path.Combine("App_Data", "ultraremote-state.json");

        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _state = LoadFromDisk();
    }

    public async Task<T> ReadAsync<T>(Func<StoreState, T> reader)
    {
        await _gate.WaitAsync();
        try
        {
            return reader(_state);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task WriteAsync(Action<StoreState> mutator)
    {
        await _gate.WaitAsync();
        try
        {
            mutator(_state);
            await PersistLockedAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<T> WriteAsync<T>(Func<StoreState, T> mutator)
    {
        await _gate.WaitAsync();
        try
        {
            T result = mutator(_state);
            await PersistLockedAsync();
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private StoreState LoadFromDisk()
    {
        if (!File.Exists(_filePath))
        {
            return new StoreState();
        }

        try
        {
            var json = File.ReadAllText(_filePath);
            return JsonSerializer.Deserialize<StoreState>(json) ?? new StoreState();
        }
        catch
        {
            return new StoreState();
        }
    }

    private async Task PersistLockedAsync()
    {
        string tmp = $"{_filePath}.tmp";
        var json = JsonSerializer.Serialize(_state, _jsonOptions);
        await File.WriteAllTextAsync(tmp, json);
        File.Move(tmp, _filePath, overwrite: true);
    }
}
