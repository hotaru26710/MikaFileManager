using System.ComponentModel;
using System.Security.Cryptography;

namespace Mika.Core;

public record VersionPolicy(int CapacityMiB = 2048, int RetentionDays = 0);

public sealed partial class Versions(PlatformStore store, long? limit = null)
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

    public static bool Inside(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(@"..\");
    }

    public static string Hash(string path)
    {
        TreeScan.CheckDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        if (TreeScan.Unsafe(new FileInfo(path))) throw new IOException("文件不存在或为链接");
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        return Hash(input);
    }

    internal static string Hash(Stream input)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent((int)Math.Clamp(input.Length, 4096, 1048576));
        try
        {
            int read;
            while ((read = input.Read(buffer)) > 0) hash.AppendData(buffer, 0, read);
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    public void Protect(string path, string? batch = null, CancellationToken token = default)
    {
        if (Protected(path, store.List<string>("protected").ToArray()))
            Save(path, "版本保护", batch, token);
    }

    internal Operation[] ProtectBatch(string[] paths, string batch, CancellationToken token = default,
        Action<int, int>? progress = null)
    {
        var roots = store.List<string>("protected").ToArray();
        if (roots.Length == 0) return [];
        var selected = paths.Where(path => Protected(path, roots)).ToArray();
        var records = SaveBatch(selected, "版本保护", batch, token, progress);
        token.ThrowIfCancellationRequested();
        // A backup may take long enough for the user to change the protected folders.
        if (!roots.SequenceEqual(store.List<string>("protected")))
            throw new IOException(UiText.T("保护范围已变化，请重新操作。"));
        return records;
    }

    static bool Protected(string path, string[] roots)
    {
        if (roots.Length == 0) return false;
        bool directory = Directory.Exists(path);
        foreach (var root in roots)
        {
            if (directory && (Inside(path, root) || Inside(root, path)))
                throw new IOException("目录包含保护范围，请先逐文件备份并解除保护");
            if (Inside(root, path)) return true;
        }
        return false;
    }

    string CheckDestination(string destination)
    {
        if (!Path.IsPathFullyQualified(destination) || destination.StartsWith(@"\\") ||
            destination.AsSpan(2).Contains(':') || destination.EndsWith('.') || destination.EndsWith(' '))
            throw new IOException("请选择本地完整文件路径");
        destination = Path.GetFullPath(destination);
        if (!LocalFiles.ValidName(Path.GetFileName(destination))) throw new IOException("请选择本地完整文件路径");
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
            Verify(op, token);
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
                Restore(op,op.Path,token);
            }
        }
    }

    public void Reverse(Operation op)
    {
        lock (Gate)
        {
            const string invalid = "无法逆转，原路径被占用、文件已变化或记录不支持";
            if (op.Action is not ("Rename" or "撤销" or "重做") || op.Hash == null || op.Identity == null ||
                !Path.IsPathFullyQualified(op.Path) || !Path.IsPathFullyQualified(op.Target) ||
                Path.GetDirectoryName(op.Path) is not { } folder || folder != Path.GetDirectoryName(op.Target) ||
                !LocalFiles.ValidName(Path.GetFileName(op.Path)) || !LocalFiles.ValidName(Path.GetFileName(op.Target)) ||
                op.Path == op.Target)
                throw new IOException(invalid);
            TreeScan.CheckDirectory(folder);
            try
            {
                using var parent = TransferJob.OpenItem(folder, 0, FileShare.ReadWrite);
                if (op.Path.Equals(op.Target, StringComparison.OrdinalIgnoreCase)
                    ? !LocalFiles.ExactName(op.Target) || LocalFiles.ExactName(op.Path) : Path.Exists(op.Path))
                    throw new IOException(invalid);
                const uint readAndDelete = 0x80010000;
                using var file = TransferJob.OpenItem(op.Target, readAndDelete, FileShare.Read);
                if (TransferJob.Revision(file).Id != op.Identity || FolderUsage.Inspect(file).Links != 1)
                    throw new IOException(invalid);
                using var input = new FileStream(file, FileAccess.Read, 1);
                if (Hash(input) != op.Hash) throw new IOException(invalid);
                if (!FileRename.Try(file, op.Path, out int error)) throw new Win32Exception(error);
            }
            catch (Win32Exception ex) { throw new IOException(ex.Message, ex); }
            store.Log(op.Action == "撤销" ? "重做" : "撤销", op.Target, op.Path, "时光机", "成功", op.Hash,identity:op.Identity);
        }
    }
}
