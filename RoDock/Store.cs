using System.Security.Cryptography;
using System.Text.Json;

namespace RoDock;

/// Encrypted-at-rest JSON using Windows DPAPI: only this Windows user on this PC can read the file.
public static class Vault
{
    public static T? Read<T>(string path) =>
        File.Exists(path) ? JsonSerializer.Deserialize<T>(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser)) : default;

    public static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Write next to it, then swap: a write that fails partway must not empty the only copy of the accounts.
        File.WriteAllBytes(path + ".tmp", ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(value), null, DataProtectionScope.CurrentUser));
        File.Move(path + ".tmp", path, overwrite: true);
    }
}

public class Store(string path)
{
    public string FilePath => path;
    public List<Account> Load() => Vault.Read<List<Account>>(path) ?? [];
    public void Save(IEnumerable<Account> accounts) => Vault.Write(path, accounts);
}
