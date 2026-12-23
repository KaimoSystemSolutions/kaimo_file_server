using System.Text.Json;
using Kaimo_File_Server.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Kaimo_File_Server.Infrastructure.Configuration;

public class ConfigRepository : IConfigRepository
{
    private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;
    private readonly IMemoryCache _cache;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);

    public ConfigRepository(IDbContextFactory<ApplicationDbContext> db, IMemoryCache cache)
    {
        _dbFactory = db;
        _cache = cache;
    }

    // ── Typed Getters ──────────────────────────

    /// <summary>Returns a string value, or the fallback if the key doesn't exist.</summary>
    public async Task<string> GetStringAsync(string key, string fallback = "")
        => await GetAsync(key, fallback);

    /// <summary>Returns an int value, or the fallback if the key doesn't exist.</summary>
    public async Task<int> GetIntAsync(string key, int fallback = 0)
        => await GetAsync(key, fallback);

    /// <summary>Returns a bool value, or the fallback if the key doesn't exist.</summary>
    public async Task<bool> GetBoolAsync(string key, bool fallback = false)
        => await GetAsync(key, fallback);

    /// <summary>Returns a double value, or the fallback if the key doesn't exist.</summary>
    public async Task<double> GetDoubleAsync(string key, double fallback = 0d)
        => await GetAsync(key, fallback);

    /// <summary>Deserializes a JSON value into T, or returns the fallback.</summary>
    public async Task<T> GetAsync<T>(string key, T fallback)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

        var cacheKey = $"cfg:{key}";

        if (_cache.TryGetValue(cacheKey, out T? cached))
            return cached!;

        var setting = await db.ConfigSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Key == key);

        if (setting is null)
            return Remember(key, fallback);

        var result = Deserialize<T>(setting.Value);
        _cache.Set(cacheKey, result, CacheTtl);
        return result;
    }

    /// <summary>Reads straight from the store, bypassing the cache, then refreshes it.</summary>
    public async Task<T> GetFreshAsync<T>(string key, T fallback)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

        var cacheKey = $"cfg:{key}";

        var setting = await db.ConfigSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Key == key);

        if (setting is null)
        {
            _cache.Remove(cacheKey);
            return Remember(key, fallback);
        }

        var result = Deserialize<T>(setting.Value);
        _cache.Set(cacheKey, result, CacheTtl);
        return result;
    }

    // ── Write ──────────────────────────────────

    /// <summary>Sets a single config value. Creates or updates.</summary>
    public Task SetAsync<T>(string key, T value)
        => SetManyAsync(new Dictionary<string, object> { [key] = value! });

    /// <summary>Sets multiple config values in a single transaction.</summary>
    public async Task SetManyAsync(Dictionary<string, object> values)
    {
        // Web, Host and Bridge all write this table. If another process inserts one of
        // the keys between our read and our insert, the unique key rejects the batch;
        // the second attempt then sees that row and updates it instead.
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await UpsertAsync(values);
                break;
            }
            catch (DbUpdateException) when (attempt == 0)
            {
            }
        }

        foreach (var key in values.Keys)
            _cache.Remove($"cfg:{key}");
    }

    private async Task UpsertAsync(Dictionary<string, object> values)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

        var keys = values.Keys.ToList();
        var existing = await db.ConfigSettings
            .Where(s => keys.Contains(s.Key))
            .ToDictionaryAsync(s => s.Key);

        foreach (var (key, value) in values)
        {
            var serialized = Serialize(value);

            if (existing.TryGetValue(key, out var setting))
            {
                setting.Previous = Normalize(setting.Value, value);
                setting.Value = serialized;
                setting.UpdatedAt = DateTime.UtcNow;
            }
            else
            {
                db.ConfigSettings.Add(new ConfigSetting
                {
                    Key = key,
                    Value = serialized,
                    Previous = _cache.Get<string>(DefaultCacheKey(key)),
                    UpdatedAt = DateTime.UtcNow
                });
            }
        }

        await db.SaveChangesAsync();
    }

    // ── Value before a change (audit log) ──────

    private static string DefaultCacheKey(string key) => $"cfg-default:{key}";

    /// <summary>Keeps the default the caller works with: it is the previous value of the first save.</summary>
    private T Remember<T>(string key, T fallback)
    {
        if (fallback is not null)
            _cache.Set(DefaultCacheKey(key), Serialize(fallback));
        return fallback;
    }

    /// <summary>The stored JSON as the current version of the setting's type reads it.</summary>
    private static string Normalize(string stored, object? value)
    {
        if (value is null or string)
            return stored;
        try
        {
            return Serialize(JsonSerializer.Deserialize(stored, value.GetType()));
        }
        catch (JsonException)
        {
            return stored;
        }
    }

    // ── Query ──────────────────────────────────

    /// <summary>Returns all config entries whose key starts with the given prefix.</summary>
    public async Task<Dictionary<string, string>> GetSectionAsync(string prefix)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

        return await db.ConfigSettings
            .AsNoTracking()
            .Where(s => s.Key.StartsWith(prefix))
            .ToDictionaryAsync(s => s.Key, s => s.Value);
    }

    // ── Delete ─────────────────────────────────

    /// <summary>Removes a config entry. Returns false if the key didn't exist.</summary>
    public async Task<bool> DeleteAsync(string key)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();

        var setting = await db.ConfigSettings.FindAsync(key);
        if (setting is null) return false;

        db.ConfigSettings.Remove(setting);
        await db.SaveChangesAsync();
        _cache.Remove($"cfg:{key}");
        return true;
    }

    // ── Serialization ──────────────────────────

    // Computed properties are never read back; stored, they would show up as changes in the audit log.
    private static readonly JsonSerializerOptions WriteOptions = new() { IgnoreReadOnlyProperties = true };

    private static T Deserialize<T>(string raw)
    {
        var type = typeof(T);

        if (type == typeof(string)) return (T)(object)raw;
        if (type == typeof(int) && int.TryParse(raw, out var i)) return (T)(object)i;
        if (type == typeof(bool) && bool.TryParse(raw, out var b)) return (T)(object)b;
        if (type == typeof(double) && double.TryParse(raw, out var d)) return (T)(object)d;

        return JsonSerializer.Deserialize<T>(raw)!;
    }

    private static string Serialize<T>(T value)
    {
        return value is string s ? s : JsonSerializer.Serialize(value, WriteOptions);
    }
}