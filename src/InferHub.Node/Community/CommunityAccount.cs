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
    private HeldReceipt? receipt;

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

            using var key = OwnerOnlyKey.LoadOrCreate(KeyFile, out var created);

            if (created)
            {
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

    /// <summary>
    /// Phase 177 D1: a token that lets requests spend this account's points at the coordinator whose receipt key has the fingerprint
    /// <paramref name="coordinator"/>, until <paramref name="expires"/>. Null when this machine does not hold the key — the account
    /// was named in the configuration, and its key is on the machine that made it.
    /// </summary>
    public string? CreateToken(string coordinator, DateTimeOffset expires)
    {
        if (KeyFile is null || !File.Exists(KeyFile))
        {
            return null;
        }

        using var key = OwnerOnlyKey.LoadOrCreate(KeyFile, out _);
        return PointsToken.Create(key, coordinator, expires);
    }

    /// <summary>Phase 176: the last receipt of the coordinator this node is connected to; null until it signed one.</summary>
    public HeldReceipt? Receipt
    {
        get => Volatile.Read(ref receipt);
        set => Volatile.Write(ref receipt, value);
    }

    /// <summary>What the coordinator last said about the account; null before it answered, or when it is older than 3.136.</summary>
    public CommunityStanding? Standing
    {
        get => Volatile.Read(ref standing);
        set => Volatile.Write(ref standing, value);
    }
}
