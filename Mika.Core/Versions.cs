using System.Security.Cryptography;

namespace Mika.Core;

public record VersionPolicy(int CapacityMiB = 2048, int RetentionDays = 0);

public sealed class Versions(PlatformStore store, long? limit = null)
{
    static readonly object Gate = new();
    string Vault => Path.Combine(store.Root, "versions");
    public VersionPolicy Policy => store.List<VersionPolicy>("policy").FirstOrDefault() ?? new();

    public void Configure(VersionPolicy policy)
    {
        if (policy.CapacityMiB < 1 || policy.RetentionDays is < 0 or > 36500)
            throw new ArgumentOutOfRangeException(nameof(policy));
        store.Put("policy","versions",policy);
    }

    void Expire(VersionPolicy policy, string incoming)
    {
        if (policy.RetentionDays == 0) return;
        var cutoff = DateTimeOffset.UtcNow.AddDays(-policy.RetentionDays);
        foreach (var group in store.List<Operation>("history")
            .Where(o => o.Action == "快照" && o.Hash != incoming && o.Hash?.Length == 64 && o.Hash.All(Uri.IsHexDigit))
            .GroupBy(o => o.Hash!))
        {
            if (group.Any(o => o.Time >= cutoff)) continue;
            string path = Path.Combine(Vault,group.Key);
            if (!File.Exists(path) || TreeScan.Unsafe(new FileInfo(path))) continue;
            File.Delete(path);
            store.Log("版本到期",path,"","时光机","备份已清理");
        }
    }

    public static bool Inside(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(@"..\");
    }

    public static string Hash(string path)
    {
        TreeScan.CheckDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        if (TreeScan.Unsafe(new FileInfo(path))) throw new IOException("文件不存在或为链接");
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    public void Protect(string path,string? batch = null)
    {
        foreach (var root in store.List<string>("protected").ToArray())
        {
            if (Directory.Exists(path) && (Inside(path, root) || Inside(root, path)))
                throw new IOException("目录包含保护范围，请先逐文件备份并解除保护");
            if (Inside(root, path)) { Save(path,"版本保护",batch); return; }
        }
    }

    public string Save(string path, string source = "手动",string? batch = null)
    {
        lock (Gate)
        {
            if (Inside(store.Root, path)) throw new IOException("不可备份版本库本身");
            string hash = Hash(path);
            var dir = Directory.CreateDirectory(Vault);
            TreeScan.CheckDirectory(Vault);
            var policy = Policy;
            Expire(policy,hash);
            string blob = Path.Combine(Vault, hash);
            if (!File.Exists(blob))
            {
                if (dir.EnumerateFiles().Sum(f => f.Length) + new FileInfo(path).Length > (limit ?? policy.CapacityMiB * 1048576L))
                    throw new IOException("版本库容量不足");
                File.Copy(path,blob);
            }
            if (Hash(blob) != hash) throw new IOException("备份损坏或源文件发生变化");
            store.Log("快照", path, blob, source, "主数据流已保存", hash,batch,FolderUsage.Inspect(path).Id);
            return hash;
        }
    }

    public string Verify(Operation op)
    {
        if (op.Action != "快照" || op.Hash?.Length != 64 || !op.Hash.All(Uri.IsHexDigit))
            throw new IOException("无内容备份");
        var blob = Path.Combine(Vault, op.Hash);
        if (Hash(blob) != op.Hash) throw new IOException("版本内容损坏");
        return blob;
    }

    string CheckDestination(string destination)
    {
        if (!Path.IsPathFullyQualified(destination) || destination.StartsWith(@"\\") ||
            destination.AsSpan(2).Contains(':') || destination.EndsWith('.') || destination.EndsWith(' '))
            throw new IOException("请选择本地完整文件路径");
        destination = Path.GetFullPath(destination);
        TreeScan.CheckDirectory(Path.GetDirectoryName(destination)!);
        if (Inside(store.Root, destination) || Path.Exists(destination)) throw new IOException("恢复位置被占用或受保护 " + destination);
        return destination;
    }

    public Operation[] PlanDeleted(string batch,CancellationToken token)
    {
        var records = store.List<Operation>("history").Where(o => o.Batch == batch).ToArray();
        var items = records.Where(o => o.Action == "Delete").ToArray();
        var snapshots = records.Where(o => o.Action == "快照").ToDictionary(o => o.Path,StringComparer.OrdinalIgnoreCase);
        if (items.Length == 0 || items.Any(o => o.Result != "批次返回" || !snapshots.ContainsKey(o.Path)) ||
            items.Length != snapshots.Count || items.Select(o => o.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Length)
            throw new IOException("该批次仅有部分备份或删除结果不明确，请逐项检查快照");
        foreach (var op in snapshots.Values)
        {
            token.ThrowIfCancellationRequested();
            CheckDestination(op.Path);
            Verify(op);
        }
        return snapshots.Values.ToArray();
    }

    public void RestoreDeleted(string batch,Operation[] approved,CancellationToken token)
    {
        lock (Gate)
        {
            var plan = PlanDeleted(batch,token);
            if (!approved.SequenceEqual(plan)) throw new IOException("恢复计划已改变");
            foreach (var op in plan)
            {
                token.ThrowIfCancellationRequested();
                Restore(op,op.Path);
            }
        }
    }

    public void Restore(Operation op, string destination)
    {
        lock (Gate)
        {
            destination = CheckDestination(destination);
            var temp = Path.Combine(Path.GetDirectoryName(destination)!, PlatformStore.NewId());
            File.Copy(Verify(op), temp);
            try
            {
                if (Hash(temp) != op.Hash) throw new IOException("恢复校验失败");
                File.Move(temp, destination);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            store.Log("恢复", op.Path, destination, "时光机", "成功", op.Hash,op.Batch);
        }
    }

    public void Reverse(Operation op)
    {
        lock (Gate)
        {
            if (op.Action is not ("Rename" or "撤销" or "重做") || op.Hash == null ||
                Path.GetDirectoryName(op.Path) != Path.GetDirectoryName(op.Target) ||
                Path.Exists(op.Path) || op.Identity == null || FolderUsage.Inspect(op.Target).Id != op.Identity ||
                Hash(op.Target) != op.Hash)
                throw new IOException("无法逆转，原路径被占用、文件已变化或记录不支持");
            File.Move(op.Target, op.Path);
            store.Log(op.Action == "撤销" ? "重做" : "撤销", op.Target, op.Path, "时光机", "成功", op.Hash,identity:op.Identity);
        }
    }
}
