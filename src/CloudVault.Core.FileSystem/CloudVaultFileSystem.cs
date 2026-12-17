using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using CloudVault.Core.Data;
using CloudVault.Core.Domain.Naming;
using Fsp;
using Fsp.Interop;
using FileInfo = Fsp.Interop.FileInfo;
using VolumeInfo = Fsp.Interop.VolumeInfo;

namespace CloudVault.Core.FileSystem;

/// <summary>Supplies file bytes (cache / network). Implemented by Core; the filesystem never talks to Google.</summary>
public interface IFileDataProvider
{
    /// <summary>Blocks until bytes are available. Throws <see cref="FileDataException"/> to map to an NT status.</summary>
    int Read(ItemRow item, long offset, Span<byte> buffer);
}

public sealed class FileDataException(int ntStatus, string message) : Exception(message)
{
    public int NtStatus { get; } = ntStatus;
}

public interface IVolumeSpace { (long Total, long Free) Get(); }

internal sealed class Node(ItemRow? row)
{
    public ItemRow? Row { get; set; } = row;      // null = virtual drive root
    public bool IsRoot => Row is null;
    public bool WriteHandle;
}

/// <summary>WinFsp filesystem over the SQLite index. Phase 1: read-only (spec 12, 25). Metadata never touches the network.</summary>
public sealed class CloudVaultFileSystem : FileSystemBase
{
    public const string Prefix = @"\cloudvault\vault";   // used when no label is given (demo mount)
    public const string ShareHost = "cloudvault";

    /// <summary>UNC share name for a drive label: Explorer shows it as "share (\\cloudvault)" unless a display label is registered (see ShellIntegration.SetDriveLabel).</summary>
    public static string ShareName(string? label)
    {
        var bad = new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' };
        var s = new string((label ?? "").Trim().Select(c => bad.Contains(c) || char.IsControl(c) ? '-' : c == ' ' ? '-' : c).ToArray());
        return s.Length == 0 ? "vault" : s;
    }
    public static string PrefixFor(string? label) => @"\" + ShareHost + @"\" + ShareName(label);
    private const int AllocationUnit = 4096;
    private const uint ATTR_DIR = 0x10, ATTR_ARCHIVE = 0x20, ATTR_READONLY = 0x01, ATTR_OFFLINE = 0x1000, ATTR_RECALL_ON_DATA_ACCESS = 0x400000;

    private readonly ReadPool _pool;
    private readonly IFileDataProvider _data;
    private readonly IVolumeSpace _space;
    private readonly Func<long, bool> _isFullyCached;
    private readonly byte[] _sd;
    private readonly string _volumeLabel;
    private readonly uint _uncachedAttr;   // spec 12.4: attribute for files that are not fully cached (0 = none)

    private readonly WriteService? _w;
    private readonly Func<string, long>? _accountFree;

    public CloudVaultFileSystem(ReadPool pool, IFileDataProvider data, IVolumeSpace space, Func<long, bool>? isFullyCached = null, string volumeLabel = "CloudVault", WriteService? writes = null, Func<string, long>? accountFree = null, bool markUncachedOffline = true, bool useRecallOnDataAccess = false)
    {
        _uncachedAttr = !markUncachedOffline ? 0 : useRecallOnDataAccess ? ATTR_RECALL_ON_DATA_ACCESS : ATTR_OFFLINE;
        _w = writes; _accountFree = accountFree;
        _pool = pool; _data = data; _space = space; _volumeLabel = volumeLabel;
        _isFullyCached = isFullyCached ?? (_ => false);
        var sid = WindowsIdentity.GetCurrent().User!.Value;
        var sddl = $"O:{sid}G:{sid}D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;{sid})";   // spec 12.3
        _sd = new RawSecurityDescriptor(sddl) is { } d ? Bin(d) : [];
    }

    private static byte[] Bin(RawSecurityDescriptor d) { var b = new byte[d.BinaryLength]; d.GetBinaryForm(b, 0); return b; }

    public override int Init(object host0)
    {
        var host = (FileSystemHost)host0;
        host.SectorSize = AllocationUnit; host.SectorsPerAllocationUnit = 1; host.MaxComponentLength = 255;
        host.FileInfoTimeout = 1000; host.CaseSensitiveSearch = false; host.CasePreservedNames = true; host.UnicodeOnDisk = true;
        host.PersistentAcls = false; host.ReparsePoints = false; host.NamedStreams = false; host.ExtendedAttributes = false;
        host.PostCleanupWhenModifiedOnly = true; host.PassQueryDirectoryPattern = true; host.FlushAndPurgeOnCleanup = false;
        host.FileSystemName = "CloudVault"; host.Prefix = PrefixFor(_volumeLabel);
        host.VolumeCreationTime = (ulong)DateTime.UtcNow.ToFileTimeUtc();
        return STATUS_SUCCESS;
    }

    public override int GetVolumeInfo(out VolumeInfo volumeInfo)
    {
        volumeInfo = default;
        var (total, free) = _space.Get();
        volumeInfo.TotalSize = (ulong)total; volumeInfo.FreeSize = (ulong)free;
        volumeInfo.SetVolumeLabel(_volumeLabel);
        return STATUS_SUCCESS;
    }

    // ---------- path resolution (SQLite only) ----------

    private ItemRow? Resolve(string path, out bool isRoot)
    {
        isRoot = false;
        var parts = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) { isRoot = true; return null; }
        using var lease = _pool.Rent();
        var repo = lease.Items;
        var cur = repo.LookupRoot(NameMapper.Key(parts[0]) is var k ? parts[0] : parts[0]);
        for (var i = 1; i < parts.Length && cur is not null; i++) cur = repo.Lookup(cur.ItemId, parts[i]);
        return cur;
    }

    private FileInfo InfoOf(ItemRow? r)
    {
        var fi = new FileInfo();
        if (r is null) { fi.FileAttributes = ATTR_DIR; return fi; }
        fi.FileAttributes = r.IsFolder ? ATTR_DIR : ATTR_ARCHIVE;
        if (!r.IsFolder)
        {
            if (r.Kind is "GOOGLE_DOC" or "SHORTCUT") fi.FileAttributes |= ATTR_READONLY;
            else if (!_isFullyCached(r.ItemId)) fi.FileAttributes |= _uncachedAttr;
        }
        var size = r.IsFolder ? 0 : SizeOf(r);
        fi.FileSize = (ulong)size;
        fi.AllocationSize = (ulong)((size + AllocationUnit - 1) / AllocationUnit * AllocationUnit);
        var created = (ulong)(r.CreatedTime ?? DateTime.UtcNow.ToFileTimeUtc());
        var modified = (ulong)(r.ModifiedTime ?? (long)created);
        fi.CreationTime = created; fi.LastWriteTime = modified; fi.ChangeTime = modified; fi.LastAccessTime = modified;
        fi.IndexNumber = (ulong)r.ItemId;
        return fi;
    }

    private static long SizeOf(ItemRow r) => r.Kind is "GOOGLE_DOC" or "SHORTCUT" ? UrlContent(r).Length : r.Size;

    internal static byte[] UrlContent(ItemRow r)
    {
        var url = r.Kind == "SHORTCUT" ? $"https://drive.google.com/open?id={r.ShortcutTarget}" : r.WebViewLink ?? "https://drive.google.com/";
        return Encoding.UTF8.GetBytes($"[InternetShortcut]\r\nURL={url}\r\n");
    }

    public override int GetSecurityByName(string fileName, out uint fileAttributes, ref byte[] securityDescriptor)
    {
        fileAttributes = 0;
        var r = Resolve(fileName, out var root);
        if (r is null && !root) return MissingStatus(fileName);
        fileAttributes = InfoOf(r).FileAttributes;
        securityDescriptor = _sd;
        return STATUS_SUCCESS;
    }

    public override int GetSecurity(object fileNode, object fileDesc, ref byte[] securityDescriptor) { securityDescriptor = _sd; return STATUS_SUCCESS; }
    public override int SetSecurity(object fileNode, object fileDesc, AccessControlSections sections, byte[] sd) => STATUS_SUCCESS;

    public override int Open(string fileName, uint createOptions, uint grantedAccess, out object fileNode, out object fileDesc, out FileInfo fileInfo, out string normalizedName)
    {
        fileNode = default!; fileDesc = default!; fileInfo = default; normalizedName = default!;
        var r = Resolve(fileName, out var root);
        if (r is null && !root) return MissingStatus(fileName);
        fileNode = new Node(r); fileInfo = InfoOf(r);
        if (r is { IsFolder: false }) _w?.Opened(r.ItemId);
        return STATUS_SUCCESS;
    }

    public override void Close(object fileNode, object fileDesc)
    {
        if (fileNode is Node { Row: { IsFolder: false } r }) _w?.Closed(r.ItemId);
    }

    private ItemRow? Fresh(Node n)
    {
        if (n.Row is null) return null;
        using var lease = _pool.Rent();
        n.Row = lease.Items.GetById(n.Row.ItemId) ?? n.Row;
        return n.Row;
    }

    public override int GetFileInfo(object fileNode, object fileDesc, out FileInfo fileInfo) { fileInfo = InfoOf(Fresh((Node)fileNode)); return STATUS_SUCCESS; }

    public override int Read(object fileNode, object fileDesc, IntPtr buffer, ulong offset, uint length, out uint bytesTransferred)
    {
        bytesTransferred = 0;
        var row = Fresh((Node)fileNode);
        if (row is null || row.IsFolder) return STATUS_INVALID_DEVICE_REQUEST;
        var size = SizeOf(row);
        if ((long)offset >= size) return STATUS_END_OF_FILE;
        var n = (int)Math.Min(length, (ulong)(size - (long)offset));
        try
        {
            var tmp = new byte[n];
            int got;
            if (row.Kind is "GOOGLE_DOC" or "SHORTCUT") { UrlContent(row).AsSpan((int)offset, n).CopyTo(tmp); got = n; }
            else if (_w?.ReadStaging(row.ItemId, (long)offset, tmp) is { } staged) got = staged;
            else got = _data.Read(row, (long)offset, tmp);
            Marshal.Copy(tmp, 0, buffer, got);
            bytesTransferred = (uint)got;
            return got == 0 ? STATUS_END_OF_FILE : STATUS_SUCCESS;
        }
        catch (FileDataException e) { return e.NtStatus; }
        catch (OperationCanceledException) { return STATUS_IO_TIMEOUT; }
        catch (Exception) { return STATUS_IO_DEVICE_ERROR; }
    }

    // ---------- directory listing ----------

    public override bool ReadDirectoryEntry(object fileNode, object fileDesc, string pattern, string marker, ref object context, out string fileName, out FileInfo fileInfo)
    {
        var node = (Node)fileNode;
        if (context is not IEnumerator<(string, FileInfo)> en)
        {
            en = Enumerate(node, pattern, marker).GetEnumerator();
            context = en;
        }
        if (en.MoveNext()) { (fileName, fileInfo) = en.Current; return true; }
        fileName = default!; fileInfo = default;
        return false;
    }

    private IEnumerable<(string, FileInfo)> Enumerate(Node dir, string? pattern, string? marker)
    {
        var like = ToLike(pattern);
        var markerKey = marker is null ? null : NameMapper.Key(marker);
        if (!dir.IsRoot)
        {
            if (marker is null) { yield return (".", InfoOf(dir.Row)); yield return ("..", InfoOf(null)); }
            else if (marker == ".") yield return ("..", InfoOf(null));
        }
        string? after = markerKey is "." or ".." ? null : markerKey;
        while (true)
        {
            List<ItemRow> page;
            using (var lease = _pool.Rent())
                page = dir.IsRoot ? lease.Items.ListRoots(after, 512, like) : lease.Items.Children(dir.Row!.ItemId, after, 512, like);
            foreach (var r in page) yield return (r.WinName, InfoOf(r));
            if (page.Count < 512) yield break;
            after = NameMapper.Key(page[^1].WinName);
        }
    }

    /// <summary>DOS wildcards -> SQL LIKE (upper-invariant key column). null = no filter.</summary>
    internal static string? ToLike(string? pattern)
    {
        if (string.IsNullOrEmpty(pattern) || pattern == "*") return null;
        var sb = new StringBuilder();
        foreach (var ch in pattern.ToUpperInvariant())
            sb.Append(ch switch { '*' => "%", '?' => "_", '%' => "\\%", '_' => "\\_", '\\' => "\\\\", _ => ch.ToString() });
        return sb.ToString();
    }

    // ---------- writes (spec 12.5) ----------


    /// <summary>Windows distinguishes "the file is missing" from "a folder on its path is missing" (callers see FileNotFound vs DirectoryNotFound).</summary>
    private int MissingStatus(string path)
    {
        var parts = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return STATUS_OBJECT_NAME_NOT_FOUND;
        var parentPath = "\\" + string.Join('\\', parts[..^1]);
        return Resolve(parentPath, out var root) is null && !root ? STATUS_OBJECT_PATH_NOT_FOUND : STATUS_OBJECT_NAME_NOT_FOUND;
    }

    private static ItemRow? ParentOf(ReadPool pool, string path, out string name)
    {
        var parts = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        name = parts.Length == 0 ? "" : parts[^1];
        if (parts.Length < 2) return null;                       // cannot create in the virtual root
        using var lease = pool.Rent(); var repo = lease.Items;
        var cur = repo.LookupRoot(parts[0]);
        for (var i = 1; i < parts.Length - 1 && cur is not null; i++) cur = repo.Lookup(cur.ItemId, parts[i]);
        return cur;
    }

    private int Fail(WriteException e) => e.NtStatus;

    private bool WouldExceedSpace(ItemRow row, long newSize)
    {
        if (_accountFree is null) return false;
        var growth = newSize - row.Size;
        return growth > 0 && growth > _accountFree(row.AccountId);
    }

    public override int Create(string fileName, uint createOptions, uint grantedAccess, uint fileAttributes, byte[] securityDescriptor, ulong allocationSize, out object fileNode, out object fileDesc, out FileInfo fileInfo, out string normalizedName)
    {
        fileNode = default!; fileDesc = default!; fileInfo = default; normalizedName = default!;
        if (_w is null) return STATUS_MEDIA_WRITE_PROTECTED;
        var parent = ParentOf(_pool, fileName, out var name);
        if (parent is null) return STATUS_ACCESS_DENIED;
        if (parent.Kind is "GOOGLE_DOC" or "SHORTCUT") return STATUS_ACCESS_DENIED;
        if (WouldExceedSpace(parent with { Size = 0 }, (long)allocationSize)) return STATUS_DISK_FULL;
        try
        {
            var isFolder = (createOptions & FILE_DIRECTORY_FILE) != 0;
            var row = _w.CreateItem(parent, name, isFolder);
            fileNode = new Node(row) { WriteHandle = true };
            fileInfo = InfoOf(row);
            if (!isFolder) _w.Opened(row.ItemId);
            return STATUS_SUCCESS;
        }
        catch (WriteException e) { return Fail(e); }
    }

    public override int Overwrite(object fileNode, object fileDesc, uint fileAttributes, bool replaceFileAttributes, ulong allocationSize, out FileInfo fileInfo)
    {
        fileInfo = default;
        if (_w is null) return STATUS_MEDIA_WRITE_PROTECTED;
        var n = (Node)fileNode; var row = Fresh(n)!;
        try { _w.Truncate(row); fileInfo = InfoOf(Fresh(n)); return STATUS_SUCCESS; } catch (WriteException e) { return Fail(e); }
    }

    public override int Write(object fileNode, object fileDesc, IntPtr buffer, ulong offset, uint length, bool writeToEndOfFile, bool constrainedIo, out uint bytesTransferred, out FileInfo fileInfo)
    {
        bytesTransferred = 0; fileInfo = default;
        if (_w is null) return STATUS_MEDIA_WRITE_PROTECTED;
        var n = (Node)fileNode; var row = Fresh(n)!;
        var off = (long)offset;
        var len = (int)length;
        if (constrainedIo) { if (off >= row.Size) { fileInfo = InfoOf(row); return STATUS_SUCCESS; } len = (int)Math.Min(len, row.Size - off); }
        if (WouldExceedSpace(row, (writeToEndOfFile ? row.Size : off) + len)) return STATUS_DISK_FULL;
        try
        {
            var tmp = new byte[len]; Marshal.Copy(buffer, tmp, 0, len);
            bytesTransferred = (uint)_w.Write(row, off, tmp, writeToEndOfFile);
            fileInfo = InfoOf(Fresh(n));
            return STATUS_SUCCESS;
        }
        catch (WriteException e) { return Fail(e); }
        catch (IOException) { return STATUS_IO_DEVICE_ERROR; }
    }

    public override int SetFileSize(object fileNode, object fileDesc, ulong newSize, bool setAllocationSize, out FileInfo fileInfo)
    {
        var n = (Node)fileNode; fileInfo = InfoOf(Fresh(n));
        if (_w is null) return STATUS_MEDIA_WRITE_PROTECTED;
        if (setAllocationSize) return STATUS_SUCCESS;
        var row = n.Row!;
        if (WouldExceedSpace(row, (long)newSize)) return STATUS_DISK_FULL;
        try { _w.SetSize(row, (long)newSize); fileInfo = InfoOf(Fresh(n)); return STATUS_SUCCESS; } catch (WriteException e) { return Fail(e); }
    }

    public override int SetBasicInfo(object fileNode, object fileDesc, uint fileAttributes, ulong creationTime, ulong lastAccessTime, ulong lastWriteTime, ulong changeTime, out FileInfo fileInfo)
    {
        var n = (Node)fileNode; fileInfo = InfoOf(Fresh(n));
        if (_w is null) return STATUS_MEDIA_WRITE_PROTECTED;
        if (lastWriteTime != 0 && lastWriteTime != ulong.MaxValue && n.Row is { IsFolder: false } r) _w.SetModifiedTime(r, (long)lastWriteTime);
        fileInfo = InfoOf(Fresh(n));
        return STATUS_SUCCESS;
    }

    public override int Flush(object fileNode, object fileDesc, out FileInfo fileInfo)
    {
        var n = (Node)fileNode; fileInfo = InfoOf(Fresh(n));
        if (n.Row is { IsFolder: false } r) _w?.Flush(r.ItemId);
        return STATUS_SUCCESS;
    }

    public override int CanDelete(object fileNode, object fileDesc, string fileName)
    {
        if (_w is null) return STATUS_MEDIA_WRITE_PROTECTED;
        var row = ((Node)fileNode).Row;
        if (row is null || row.ParentItemId is null) return STATUS_ACCESS_DENIED;          // drive root and account roots stay
        if (row.IsFolder)
        {
            using var lease = _pool.Rent();
            if (lease.Items.Children(row.ItemId, null, 1).Count > 0) return STATUS_DIRECTORY_NOT_EMPTY;
        }
        return STATUS_SUCCESS;
    }

    public override void Cleanup(object fileNode, object fileDesc, string fileName, uint flags)
    {
        if (_w is null) return;
        if ((flags & CleanupDelete) != 0 && ((Node)fileNode).Row is { ParentItemId: not null } row)
        {
            var fresh = Fresh((Node)fileNode) ?? row;
            try { _w.Delete(fresh); } catch (WriteException) { }
        }
    }

    public override int Rename(object fileNode, object fileDesc, string fileName, string newFileName, bool replaceIfExists)
    {
        if (_w is null) return STATUS_MEDIA_WRITE_PROTECTED;
        var n = (Node)fileNode; var row = Fresh(n);
        if (row is null || row.ParentItemId is null) return STATUS_ACCESS_DENIED;           // renaming an account root only changes its label (Settings)
        var parts = newFileName.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return STATUS_ACCESS_DENIED;
        using var lease = _pool.Rent(); var repo = lease.Items;
        var newParent = repo.LookupRoot(parts[0]);
        for (var i = 1; i < parts.Length - 1 && newParent is not null; i++) newParent = repo.Lookup(newParent.ItemId, parts[i]);
        if (newParent is null) return STATUS_OBJECT_PATH_NOT_FOUND;
        try { _w.Rename(row, newParent, parts[^1], replaceIfExists); return STATUS_SUCCESS; }
        catch (WriteException e) { return Fail(e); }
    }
}
