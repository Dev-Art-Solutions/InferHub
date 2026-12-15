using System.Security.Cryptography;
using System.Text;
using InferHub.Node.Configuration;
using InferHub.Shared.Community;
using Microsoft.Extensions.Options;

namespace InferHub.Node.Community;

/// <summary>
/// Phase 175 D3: whose the points this node earns are. <c>Node:Community:Account</c> when the owner named one — a second machine
/// of the same person — else the account of a key made here once, <c>&lt;DataDirectory&gt;/community/account.pem</c>. The key never
/// leaves the machine: only the account derived from it is sent.
/// </summary>
public sealed class CommunityAccount
{
    private const string FolderName = "community";
    private const string KeyFileName = "account.pem";

    private CommunityStanding? standing;

    public CommunityAccount(IOptions<NodeOptions> options, IHostEnvironment environment, ILogger<CommunityAccount> logger)
    {
        var node = options.Value;

        if (!node.Community.Enabled)
        {
            return;
        }

        Enabled = true;

        if (AccountId.Normalize(node.Community.Account) is { } named)
        {
            Account = named;
        }
        else
        {
            var root = string.IsNullOrWhiteSpace(node.DataDirectory) ? environment.ContentRootPath : node.DataDirectory;
            KeyFile = Path.Combine(root, FolderName, KeyFileName);

            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

            if (File.Exists(KeyFile))
            {
                key.ImportFromPem(File.ReadAllText(KeyFile));
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(KeyFile)!);
                WriteOwnerOnly(KeyFile, key.ExportPkcs8PrivateKeyPem());
                logger.LogWarning("Made the community account's key, {File}. Keep a copy: whoever holds it holds the points, and it cannot be made again", KeyFile);
            }

            Account = AccountId.FromPublicKey(key.ExportSubjectPublicKeyInfo());
        }

        logger.LogInformation("This node works for the community and earns for {Account}", Account);
    }

    public bool Enabled { get; }

    public string? Account { get; }

    /// <summary>Where the key is, or null when the account was named in the configuration.</summary>
    public string? KeyFile { get; }

    /// <summary>What the coordinator last said about the account; null before it answered, or when it is older than 3.136.</summary>
    public CommunityStanding? Standing
    {
        get => Volatile.Read(ref standing);
        set => Volatile.Write(ref standing, value);
    }

    private static void WriteOwnerOnly(string path, string content)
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
