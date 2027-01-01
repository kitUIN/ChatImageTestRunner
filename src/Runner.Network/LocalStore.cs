using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace Runner.Network;

// Separate purposes prevent a worker credential from being read as controller state.
internal sealed class LocalStore
{
    private readonly string _path;
    private readonly IDataProtector _protector;

    public LocalStore(string stateDir, string role)
    {
        var dir = Path.GetFullPath(Path.Combine(stateDir, "network"));
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(dir);
        else
            Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        _path = Path.Combine(dir, role + ".bin");
        var provider = DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(dir, "keys")), options =>
        {
            options.SetApplicationName("ChatImageTestRunner");
            if (OperatingSystem.IsWindows())
                options.ProtectKeysWithDpapi();
        });
        _protector = provider.CreateProtector("network.v1." + role);
    }

    public T? Read<T>() where T : class => !File.Exists(_path) ? null
        : JsonSerializer.Deserialize<T>(_protector.Unprotect(File.ReadAllBytes(_path)))
            ?? throw new InvalidDataException("Invalid saved network identity.");

    public void Write<T>(T state)
    {
        var bytes = _protector.Protect(JsonSerializer.SerializeToUtf8Bytes(state));
        var temp = _path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, _path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
