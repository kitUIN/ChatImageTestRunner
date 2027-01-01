using System.Security.Cryptography;
using System.Text;
using Runner.Core;
using Runner.Worker;

namespace Runner.Services.Compatibility;

internal sealed record CatalogGrant(int ProtocolVersion, string Catalog, string Adapter, long Generation, Artifact? Update);
internal sealed record CatalogApproval(CatalogGrant Grant, byte[] PublicKey, byte[] Signature);

public static class CatalogTrust
{
    private const string Purpose = "ChatImageTestRunner/environment/v1\n";
    private static byte[] Payload(CatalogGrant value) => Encoding.UTF8.GetBytes(Purpose + Protocol.Encode(value));

    internal static CatalogApproval Sign(ECDsa key, CatalogGrant record) =>
        new(record, key.ExportSubjectPublicKeyInfo(), key.SignData(Payload(record),HashAlgorithmName.SHA256));

    internal static CatalogGrant Validate(CatalogApproval approval, string publisher, string catalog, string adapter)
    {
        var grant = approval.Grant;
        if (grant.ProtocolVersion != 1 || grant.Generation < 1 || grant.Catalog != catalog || grant.Adapter != adapter ||
            !Protocol.IsSha(catalog) || !Protocol.IsSha(adapter) || Protocol.Hash(approval.PublicKey) != publisher)
            throw new InvalidDataException("未获授权的环境发布者、目录或协议版本");
        using var verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(approval.PublicKey, out int bytes);
        if (bytes != approval.PublicKey.Length ||
            !verifier.VerifyData(Payload(grant),approval.Signature,HashAlgorithmName.SHA256))
            throw new InvalidDataException("环境发布签名无效");
        return grant;
    }

    internal static string KeyName(string dataDir) => "ChatImageRunner-" + Protocol.Digest(Path.GetFullPath(dataDir));

    public static string Approve(string dataDir, string catalog, string? update, long generation)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (generation < 1) throw new ArgumentException("需要正整数发行序号");
        var keyName = KeyName(dataDir);
        using var key = CngKey.Exists(keyName) ? CngKey.Open(keyName) :
            CngKey.Create(CngAlgorithm.ECDsaP256,keyName,new CngKeyCreationParameters { KeyUsage = CngKeyUsages.Signing });
        using var signer = new ECDsaCng(key);
        Artifact? build = null;
        if (update != null)
        {
            if (Environment.ProcessPath == null || CompatPlan.Digest(update) != CompatPlan.Digest(Environment.ProcessPath))
                throw new ArgumentException("请用拟发布的同一版本单文件 CLI 签署更新");
            OfflineUpdate.ValidateCli(update);
            build = new(CompatPlan.Digest(update),new FileInfo(update).Length);
            File.Copy(update,Path.Combine(Path.GetDirectoryName(catalog)!,"objects",build.Sha256),true);
        }
        var approval = Sign(signer,new(1,CompatPlan.Digest(catalog),ManagedEnvironment.AdapterHash,generation,build));
        File.WriteAllText(catalog+".approval",Protocol.Encode(approval));
        return Protocol.Hash(approval.PublicKey);
    }

    // A pairing or a catalog pin never grants permission to replace a program. The
    // currently running agent AND the local profile used on restart must opt in.
    internal static string? UpdateBlocker(string dir, CatalogGrant grant, string current,
        string? publisher, bool autoUpdate)
    {
        if (grant.Update is not { } update || current == update.Sha256) return null;
        if (!autoUpdate || !Protocol.IsSha(publisher)) return "UPDATE_NOT_AUTHORIZED";
        var profile = Path.Combine(dir,"agent.json");
        if (!File.Exists(profile) || File.GetAttributes(profile).HasFlag(FileAttributes.ReparsePoint))
            return "UPDATE_PROFILE_MISSING";
        var saved = Protocol.Decode<string[]>(File.ReadAllText(profile));
        int pin = Array.IndexOf(saved,"--trust-publisher");
        if (pin < 0 || pin+1 >= saved.Length || saved[pin+1] != publisher ||
            saved.Count(x => x == "--trust-publisher") != 1 || saved.Count(x => x == "--auto-update") != 1 ||
            saved.Any(x => x is "--trust-catalog" or "--install-startup" or "--once" or "--address" or "--data-dir"))
            return "UPDATE_NOT_AUTHORIZED";
        var previous = Path.Combine(dir,"agent-generation");
        return File.Exists(previous) && (!long.TryParse(File.ReadAllText(previous),out var last) || last >= grant.Generation)
            ? "STALE_GENERATION" : null;
    }

    internal static async Task<bool> UpgradeAsync(string dir, CatalogApproval approval, string publisher,
        string catalog, string adapter, bool autoUpdate, RemoteSource source, CancellationToken ct)
    {
        var grant = Validate(approval,publisher,catalog,adapter);
        if (grant.Update is not { } update || !autoUpdate) return false;
        if (!Protocol.IsSha(update.Sha256) || update.Size is <= 0 or > 536870912)
            throw new InvalidDataException("更新描述无效");
        var current = CompatPlan.Digest(Environment.ProcessPath!);
        if (UpdateBlocker(dir,grant,current,publisher,autoUpdate) is { } reason) throw new InvalidDataException(reason);
        var previous = Path.Combine(dir,"agent-generation");
        string? previousValue = File.Exists(previous) ? File.ReadAllText(previous) : null;
        if (previousValue != null && long.Parse(previousValue) >= grant.Generation) return false;
        void CommitGeneration(string value)
        {
            File.WriteAllText(previous + ".new",value);
            File.Move(previous + ".new",previous,true);
        }
        var same = current == update.Sha256;
        if (!same)
        {
            var cache = new VerifiedCache(Path.Combine(dir,"objects"));
            await cache.PopulateAsync([new(update.Sha256,update.Sha256,update.Size)],source,_=>{},ct,true);
            var temp = Path.Combine(dir,Guid.NewGuid().ToString("N")+".exe");
            try
            {
                File.Copy(cache.Location(update.Sha256),temp);
                await OfflineUpdate.StageAsync(dir,temp,update.Sha256,ct);
            }
            finally { File.Delete(temp); }
            if (UpdateBlocker(dir,grant,current,publisher,autoUpdate) is { } changed)
                throw new InvalidDataException(changed);
        }
        // No fallible cleanup after handing off to the helper. The old process must
        // exit immediately for the atomic replacement and agent-start to complete.
        CommitGeneration(grant.Generation.ToString());
        if (!same)
        {
            try { OfflineUpdate.ApplyOnExit(dir,false); }
            catch
            {
                if (previousValue == null) File.Delete(previous);
                else CommitGeneration(previousValue);
                throw;
            }
        }
        return !same;
    }
}
