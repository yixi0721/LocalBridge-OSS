using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalBridge.Windows.Connection;

internal sealed record DevicePermissions(bool Files, bool AutoReceive, bool Text, bool Codes)
{
    public static DevicePermissions Initial { get; } = new(true, false, true, false);
}

internal sealed record SavedDevice(string Id, string Name, string Association, DevicePermissions Permissions,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CompanionCodeGrant = null);

internal sealed class DeviceTrust : IDisposable
{
    public string Id { get; }
    public X509Certificate2 Certificate { get; }
    public Dictionary<string, SavedDevice> Devices { get; private set; }
    private readonly string _file;
    private readonly FileStream _lock;

    public DeviceTrust(string directory, string keyName)
    {
        Directory.CreateDirectory(directory);
        _lock = File.Open(Path.Combine(directory, "instance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            _file = Path.Combine(directory, "devices.json");
            Devices = File.Exists(_file)
                ? (JsonSerializer.Deserialize<SavedDevice[]>(File.ReadAllBytes(_file)) ?? throw new InvalidDataException())
                    .ToDictionary(device => device.Id)
                : new();
            if (Devices.Values.Any(device => !LanWire.IsId(device.Id) || !LanWire.IsId(device.Association) ||
                LanWire.Name(device.Name) is null || device.Permissions is null ||
                device.CompanionCodeGrant is not null && !CompanionWire.IsId(device.CompanionCodeGrant)))
                throw new InvalidDataException("LocalBridge devices file.");

            Certificate = OpenCertificate(directory, keyName);
            Id = LanWire.Identity(Certificate.RawData);
        }
        catch
        {
            _lock.Dispose();
            throw;
        }
    }

    public void Put(SavedDevice device)
    {
        var next = new Dictionary<string, SavedDevice>(Devices) { [device.Id] = device };
        Save(next);
    }

    public void Remove(string id)
    {
        var next = new Dictionary<string, SavedDevice>(Devices);
        if (next.Remove(id)) Save(next);
    }

    private void Save(Dictionary<string, SavedDevice> next)
    {
        WriteAtomically(_file, JsonSerializer.SerializeToUtf8Bytes(next.Values));
        Devices = next;
    }

    private static X509Certificate2 OpenCertificate(string directory, string keyName)
    {
        var path = Path.Combine(directory, "identity.cer");
        using var key = CngKey.Exists(keyName) ? CngKey.Open(keyName) : CngKey.Create(CngAlgorithm.ECDsaP256, keyName);
        using var signer = new ECDsaCng(key);
        if (!File.Exists(path))
        {
            var request = new CertificateRequest("CN=LocalBridge", signer, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            var now = DateTimeOffset.UtcNow;
            using var created = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
            WriteAtomically(path, created.RawData);
        }

        using var certificate = X509CertificateLoader.LoadCertificateFromFile(path);
        return certificate.CopyWithPrivateKey(signer);
    }

    private static void WriteAtomically(string path, byte[] data)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public void Dispose()
    {
        Certificate.Dispose();
        _lock.Dispose();
    }
}
