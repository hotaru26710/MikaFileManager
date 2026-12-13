using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Mika.Core;

internal sealed class NtfsVolume : IDisposable
{
    const uint EnumMft = 0x900b3, QueryJournal = 0x900f4, ReadJournal = 0x900bb;
    readonly SafeFileHandle handle;
    readonly byte[] buffer = new byte[65536];
    public Checkpoint End { get; }
    public long First { get; }

    public NtfsVolume(string root)
    {
        handle = CreateFileW(@"\\.\" + root[..2], 0x80000000, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            if (Control(QueryJournal, []) < 32) throw new InvalidDataException("USN 日志信息不完整");
            First = Math.Max(BitConverter.ToInt64(buffer, 8), BitConverter.ToInt64(buffer, 24));
            End = new(BitConverter.ToInt64(buffer), BitConverter.ToInt64(buffer, 16));
        }
        catch { Dispose(); throw; }
    }

    public IEnumerable<Node> Read(long? start)
    {
        // MFT_ENUM_DATA_V0 or READ_USN_JOURNAL_DATA_V0, both use a 64-bit continuation.
        var input = new byte[start.HasValue ? 40 : 24];
        if (start.HasValue)
        {
            BitConverter.GetBytes(start.Value).CopyTo(input, 0);
            BitConverter.GetBytes(uint.MaxValue).CopyTo(input, 8);
            BitConverter.GetBytes(End.Journal).CopyTo(input, 32);
        }
        else BitConverter.GetBytes(long.MaxValue).CopyTo(input, 16);

        while (!start.HasValue || BitConverter.ToInt64(input) < End.Next)
        {
            int size = Control(start.HasValue ? ReadJournal : EnumMft, input);
            if (size == 0 && !start.HasValue) yield break;
            if (size < 8 || BitConverter.ToInt64(buffer) <= BitConverter.ToInt64(input))
                throw new InvalidDataException("无效的 NTFS 续读位置");
            Array.Copy(buffer, input, 8);
            foreach (var item in Decode(buffer, size)) yield return item;
        }
    }

    internal static IEnumerable<Node> Decode(byte[] data, int size)
    {
        for (int pos = 8; pos < size;)
        {
            if (size - pos < 60 || BitConverter.ToUInt16(data, pos + 4) != 2)
                throw new InvalidDataException("不支持的 USN 记录");
            int length = BitConverter.ToInt32(data, pos);
            int count = BitConverter.ToUInt16(data, pos + 56);
            int offset = BitConverter.ToUInt16(data, pos + 58);
            if (length > size - pos || offset < 60 || offset + count > length || count % 2 != 0)
                throw new InvalidDataException("USN 文件名越界");
            long id = BitConverter.ToInt64(data, pos + 8);
            long parent = BitConverter.ToInt64(data, pos + 16);
            var reason = BitConverter.ToUInt32(data, pos + 40);
            var attributes = BitConverter.ToUInt32(data, pos + 52);
            if (id != parent)
                yield return new(id, parent, Encoding.Unicode.GetString(data, pos + offset, count),
                    (attributes & 16) != 0, (reason & 0x200) != 0);
            pos += length;
        }
    }

    int Control(uint code, byte[] input)
    {
        if (DeviceIoControl(handle, code, input, input.Length, buffer, buffer.Length, out int size, IntPtr.Zero))
            return size;
        int error = Marshal.GetLastWin32Error();
        if (code == EnumMft && error == 38) return 0;
        throw new Win32Exception(error);
    }

    public void Dispose() => handle.Dispose();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input, int length,
        [Out] byte[] output, int capacity, out int size, IntPtr overlapped);
}
