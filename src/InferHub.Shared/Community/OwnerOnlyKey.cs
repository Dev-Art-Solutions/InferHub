using System.Security.Cryptography;
using System.Text;

namespace InferHub.Shared.Community;

/// <summary>A P-256 key made once and kept in a file only its owner can read: an account's (175 D3), a coordinator's receipts' (176 D5).</summary>
public static class OwnerOnlyKey
{
    public static ECDsa LoadOrCreate(string path, out bool created)
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        try
        {
            created = !File.Exists(path);

            if (created)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                Write(path, key.ExportPkcs8PrivateKeyPem());
            }
            else
            {
                key.ImportFromPem(File.ReadAllText(path));
            }

            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    private static void Write(string path, string content)
    {
        // Created with its mode rather than changed after: a key others could read for a moment is a key others may have.
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };

        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var stream = new FileStream(path, options);
        stream.Write(Encoding.ASCII.GetBytes(content));
        stream.Flush(flushToDisk: true);
    }
}
