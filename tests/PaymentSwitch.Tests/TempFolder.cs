namespace PaymentSwitch.Tests;

public sealed class TempFolder : IDisposable
{
    private readonly string _path = Directory.CreateTempSubdirectory("payment-switch-tests-").FullName;

    public string File(string name) => Path.Combine(_path, name);

    public void Dispose() => Directory.Delete(_path, recursive: true);
}
