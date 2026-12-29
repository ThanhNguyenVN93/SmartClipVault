using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace SmartClipVault.Services;

public static class PromptMemoryService
{
    private const int MaxEntries = 200;
    private static readonly Lock SyncLock = new();

    private static string DefaultFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SmartClipVault",
        "prompt-vars.json");

    private static string DefaultProfilesPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SmartClipVault",
        "prompt-profiles.json");

    public static Dictionary<string, Dictionary<string, string>> LoadProfiles(string? filePath = null)
    {
        var path = string.IsNullOrWhiteSpace(filePath) ? DefaultProfilesPath : filePath;
        lock (SyncLock)
        {
            try
            {
                if (!File.Exists(path))
                    return new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

                var json = File.ReadAllText(path);
                var loaded = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(json);
                return loaded is null
                    ? new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, Dictionary<string, string>>(loaded, StringComparer.OrdinalIgnoreCase);
            }
            catch
            {
                return new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    public static void SaveProfile(string profileName, IReadOnlyDictionary<string, string> values, string? filePath = null)
    {
        if (string.IsNullOrWhiteSpace(profileName))
            return;

        var path = string.IsNullOrWhiteSpace(filePath) ? DefaultProfilesPath : filePath;
        lock (SyncLock)
        {
            try
            {
                var profiles = LoadProfilesUnsafe(path);
                var safeValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in values)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && !SecretDetector.IsSensitive(kv.Value))
                        safeValues[kv.Key] = kv.Value;
                }
                profiles[profileName.Trim()] = safeValues;

                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);

                var tmp = path + ".tmp";
                var json = JsonSerializer.Serialize(profiles, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(tmp, json);
                File.Move(tmp, path, overwrite: true);
            }
            catch
            {
            }
        }
    }

    public static void DeleteProfile(string profileName, string? filePath = null)
    {
        if (string.IsNullOrWhiteSpace(profileName))
            return;

        var path = string.IsNullOrWhiteSpace(filePath) ? DefaultProfilesPath : filePath;
        lock (SyncLock)
        {
            try
            {
                var profiles = LoadProfilesUnsafe(path);
                if (!profiles.Remove(profileName.Trim()))
                    return;

                var tmp = path + ".tmp";
                var json = JsonSerializer.Serialize(profiles, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(tmp, json);
                File.Move(tmp, path, overwrite: true);
            }
            catch
            {
            }
        }
    }

    private static Dictionary<string, Dictionary<string, string>> LoadProfilesUnsafe(string path)
    {
        try
        {
            if (!File.Exists(path))
                return new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            var json = File.ReadAllText(path);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(json);
            return loaded is null
                ? new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, Dictionary<string, string>>(loaded, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public static Dictionary<string, string> Load(string? filePath = null)
    {
        var path = string.IsNullOrWhiteSpace(filePath) ? DefaultFilePath : filePath;
        lock (SyncLock)
        {
            try
            {
                if (!File.Exists(path))
                    return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                var json = File.ReadAllText(path);
                var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                return loaded is null
                    ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(loaded, StringComparer.OrdinalIgnoreCase);
            }
            catch
            {
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    public static void SaveValues(IReadOnlyDictionary<string, string> values, string? filePath = null)
    {
        if (values.Count == 0)
            return;

        var path = string.IsNullOrWhiteSpace(filePath) ? DefaultFilePath : filePath;
        lock (SyncLock)
        {
            try
            {
                var merged = LoadUnsafe(path);
                foreach (var kv in values)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key))
                        continue;

                    if (string.IsNullOrEmpty(kv.Value) || SecretDetector.IsSensitive(kv.Value))
                        merged.Remove(kv.Key);
                    else
                        merged[kv.Key] = kv.Value;
                }

                while (merged.Count > MaxEntries)
                {
                    using var e = merged.GetEnumerator();
                    if (!e.MoveNext()) break;
                    merged.Remove(e.Current.Key);
                }

                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);

                var tmp = path + ".tmp";
                var json = JsonSerializer.Serialize(merged, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(tmp, json);
                File.Move(tmp, path, overwrite: true);
            }
            catch
            {
                // Best-effort persistence; never block prompt usage.
            }
        }
    }

    private static Dictionary<string, string> LoadUnsafe(string path)
    {
        try
        {
            if (!File.Exists(path))
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var json = File.ReadAllText(path);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            return loaded is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(loaded, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }
}
