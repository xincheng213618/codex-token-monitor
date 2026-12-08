using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace CodexTokenMonitor;

internal sealed class GeminiCredential(string? userName, byte[] blob) : IDisposable
{
    public string? UserName { get; } = userName;
    public byte[] Blob { get; } = blob;
    public void Dispose() => CryptographicOperations.ZeroMemory(Blob);
}

internal interface IGeminiCredentialStore
{
    GeminiCredential? Read(string target);
    IReadOnlyList<GeminiSavedAccount> ListProfiles(string prefix);
    void Write(string target, string? userName, byte[] blob);
    void Delete(string target);
}

internal sealed class GeminiWindowsCredentialStore : IGeminiCredentialStore
{
    private const uint GenericCredential = 1;
    private const uint PersistLocalMachine = 2;
    private const int CredentialBlobLimit = 2560;
    private const int NotFound = 1168;

    public GeminiCredential? Read(string target)
    {
        if (!CredRead(target, GenericCredential, 0, out var result))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == NotFound) return null;
            throw StorageError("读取", error);
        }

        try
        {
            var entry = Marshal.PtrToStructure<Credential>(result);
            if (entry.BlobLength is 0 or > CredentialBlobLimit || entry.Blob == IntPtr.Zero)
                throw new InvalidOperationException("Windows 凭据管理器中的 Antigravity 凭据格式不受支持。");
            var buffer = new byte[entry.BlobLength];
            Marshal.Copy(entry.Blob, buffer, 0, buffer.Length);
            return new GeminiCredential(entry.UserName, buffer);
        }
        finally { CredFree(result); }
    }

    public IReadOnlyList<GeminiSavedAccount> ListProfiles(string prefix)
    {
        if (!CredEnumerate(prefix + "*", 0, out var count, out var result))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == NotFound) return [];
            throw StorageError("列出", error);
        }

        try
        {
            var profiles = new List<GeminiSavedAccount>();
            for (var index = 0; index < count; index++)
            {
                var entry = Marshal.PtrToStructure<Credential>(Marshal.ReadIntPtr(result, index * IntPtr.Size));
                if (entry.Type == GenericCredential && entry.UserName is { Length: > 0 } email &&
                    entry.TargetName is { } name && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    profiles.Add(new GeminiSavedAccount(name[prefix.Length..], email));
            }
            return profiles;
        }
        finally { CredFree(result); }
    }

    public void Write(string target, string? userName, byte[] blob)
    {
        if (blob.Length is 0 or > CredentialBlobLimit)
            throw new InvalidOperationException("Antigravity 凭据超出 Windows 凭据管理器支持的大小。");
        var pinned = GCHandle.Alloc(blob, GCHandleType.Pinned);
        try
        {
            var entry = new Credential
            {
                Type = GenericCredential,
                TargetName = target,
                BlobLength = (uint)blob.Length,
                Blob = pinned.AddrOfPinnedObject(),
                Persist = PersistLocalMachine,
                UserName = userName,
            };
            if (!CredWrite(ref entry, 0)) throw StorageError("保存", Marshal.GetLastPInvokeError());
        }
        finally { pinned.Free(); }
    }

    public void Delete(string target)
    {
        if (CredDelete(target, GenericCredential, 0)) return;
        var error = Marshal.GetLastPInvokeError();
        if (error != NotFound) throw StorageError("删除", error);
    }

    private static InvalidOperationException StorageError(string operation, int error) =>
        new($"Windows 凭据管理器无法{operation} Gemini 账号凭据（错误 {error}）。");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public string? TargetName;
        public IntPtr Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint BlobLength;
        public IntPtr Blob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredEnumerateW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredEnumerate(string filter, uint flags, out uint count, out IntPtr credentials);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref Credential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern void CredFree(IntPtr buffer);
}
