using System.Runtime.InteropServices;
using System.Text;

namespace Ricochet.Ftp.Core.Security;

public sealed record StoredCredential(string User, string Secret);

/// <summary>Where secrets are kept. An interface so tests can use memory.</summary>
public interface ICredentialStore
{
    StoredCredential? Read(string target);

    void Write(string target, string user, string secret);

    void Delete(string target);
}

/// <summary>
/// Windows Credential Manager, through advapi32.
/// </summary>
/// <remarks>
/// <para>
/// Called directly rather than through <c>PasswordVault</c>, which behaves
/// inconsistently in unpackaged apps. Entries are generic credentials with
/// local-machine persistence, readable only by this Windows user, and show up
/// in Control Panel → Credential Manager under "Ricochet.Ftp/…", where the
/// user can see or remove them.
/// </para>
/// <para>
/// The secret is stored as UTF-16, which is what Credential Manager's own
/// UI expects for generic credentials.
/// </para>
/// </remarks>
public sealed class WindowsCredentialStore : ICredentialStore
{
    private const int CredTypeGeneric = 1;
    private const int CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;

    public StoredCredential? Read(string target)
    {
        if (!CredRead(target, CredTypeGeneric, 0, out var handle))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorNotFound) return null;
            throw new InvalidOperationException($"Credential Manager refused to read {target} (error {error}).");
        }

        try
        {
            var credential = Marshal.PtrToStructure<Credential>(handle);
            var secret = credential.CredentialBlobSize == 0
                ? string.Empty
                : Marshal.PtrToStringUni(credential.CredentialBlob, (int)credential.CredentialBlobSize / 2);
            return new StoredCredential(credential.UserName ?? string.Empty, secret);
        }
        finally
        {
            CredFree(handle);
        }
    }

    public void Write(string target, string user, string secret)
    {
        var bytes = Encoding.Unicode.GetBytes(secret);
        var blob = Marshal.AllocHGlobal(Math.Max(bytes.Length, 1));
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var credential = new Credential
            {
                Type = CredTypeGeneric,
                TargetName = target,
                UserName = string.IsNullOrEmpty(user) ? "ricochet" : user,
                CredentialBlob = blob,
                CredentialBlobSize = (uint)bytes.Length,
                Persist = CredPersistLocalMachine,
                Comment = "Saved by Ricochet FTP",
            };
            if (!CredWrite(ref credential, 0))
            {
                throw new InvalidOperationException(
                    $"Credential Manager refused to save {target} (error {Marshal.GetLastWin32Error()}).");
            }
        }
        finally
        {
            // Don't leave the secret lying in unmanaged memory.
            Marshal.Copy(new byte[bytes.Length], 0, blob, bytes.Length);
            Marshal.FreeHGlobal(blob);
        }
    }

    public void Delete(string target)
    {
        if (!CredDelete(target, CredTypeGeneric, 0))
        {
            var error = Marshal.GetLastWin32Error();
            if (error != ErrorNotFound)
            {
                throw new InvalidOperationException($"Credential Manager refused to delete {target} (error {error}).");
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags;
        public int Type;
        public string TargetName;
        public string? Comment;
        public long LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref Credential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, int type, int flags);

    [DllImport("advapi32.dll", SetLastError = false)]
    private static extern void CredFree(IntPtr buffer);
}

/// <summary>Secrets in memory, for tests.</summary>
public sealed class MemoryCredentialStore : ICredentialStore
{
    private readonly Dictionary<string, StoredCredential> _items = new(StringComparer.OrdinalIgnoreCase);

    public StoredCredential? Read(string target) => _items.GetValueOrDefault(target);

    public void Write(string target, string user, string secret) => _items[target] = new(user, secret);

    public void Delete(string target) => _items.Remove(target);
}
