using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace TechSupportBatchSubmitter.Wpf.Consultation;

internal sealed record BoundCredential(string Login, string Password);

internal sealed record AccountChoice(int Slot, string Label)
{
    public static AccountChoice Sender { get; } = new(1, "发起账号");
    public static AccountChoice Handler { get; } = new(2, "处理账号");
}

internal sealed class BoundAccounts
{
    private const int SlotCount = 2;

    private readonly string _directory;

    public BoundAccounts(string? directory = null)
    {
        _directory = directory ??
            Path.Combine(Services.ApplicationPaths.RootDirectory, "ProvincialConsultation", "Accounts");
    }

    public BoundCredential? Read(int slot)
    {
        var path = SlotPath(slot);
        if (!File.Exists(path))
        {
            return null;
        }

        var encoded = File.ReadAllBytes(path);
        var plain = ProtectedData.Unprotect(encoded, null, DataProtectionScope.CurrentUser);
        try
        {
            return JsonSerializer.Deserialize<BoundCredential>(plain)
                ?? throw new InvalidDataException("无法读取该账号绑定。");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public void Save(int slot, string login, string password)
    {
        var destination = SlotPath(slot);
        login = login.Trim();
        if (login.Length == 0 || password.Length == 0)
        {
            throw new ArgumentException("请输入登录名和密码。");
        }
        if (string.Equals(Read(slot == 1 ? 2 : 1)?.Login, login, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("发起账号和处理账号须绑定不同的登录名。");
        }

        var plain = JsonSerializer.SerializeToUtf8Bytes(new BoundCredential(login, password));
        try
        {
            var encoded = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(_directory);
            var temporary = Path.Combine(_directory, $"{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllBytes(temporary, encoded);
                File.Move(temporary, destination, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public void Remove(int slot) => File.Delete(SlotPath(slot));

    private string SlotPath(int slot)
    {
        if (slot is < 1 or > SlotCount)
        {
            throw new ArgumentOutOfRangeException(nameof(slot));
        }
        return Path.Combine(_directory, $"account-{slot}.dat");
    }
}
