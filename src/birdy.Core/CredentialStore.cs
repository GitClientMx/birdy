using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace birdy.Core;

/// <summary>Keeps the login of the camera in the Credential Manager of Windows, encrypted for this user.</summary>
[SupportedOSPlatform("windows")]
public sealed class CredentialStore(string target = "birdy/camera")
{
    private const int GenericType = 1;
    private const int PersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;

    public void Save(string userName, string password)
    {
        var secret = Encoding.Unicode.GetBytes(password);
        var blob = Marshal.AllocHGlobal(secret.Length);

        try
        {
            Marshal.Copy(secret, 0, blob, secret.Length);
            var credential = new NativeCredential
            {
                Type = GenericType,
                TargetName = target,
                CredentialBlobSize = secret.Length,
                CredentialBlob = blob,
                Persist = PersistLocalMachine,
                UserName = userName,
            };

            if (!CredWrite(ref credential, 0))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
        }
        finally
        {
            Marshal.FreeHGlobal(blob);
        }
    }

    public NetworkCredential? Load()
    {
        if (!CredRead(target, GenericType, 0, out var pointer))
        {
            var error = Marshal.GetLastPInvokeError();

            return error == ErrorNotFound ? null : throw new Win32Exception(error);
        }

        try
        {
            var credential = Marshal.PtrToStructure<NativeCredential>(pointer);
            var secret = new byte[credential.CredentialBlobSize];

            if (secret.Length > 0)
            {
                Marshal.Copy(credential.CredentialBlob, secret, 0, secret.Length);
            }

            return new NetworkCredential(credential.UserName, Encoding.Unicode.GetString(secret));
        }
        finally
        {
            CredFree(pointer);
        }
    }

    public void Delete()
    {
        if (!CredDelete(target, GenericType, 0) && Marshal.GetLastPInvokeError() is var error and not ErrorNotFound)
        {
            throw new Win32Exception(error);
        }
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref NativeCredential credential, int flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, int type, int flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr credential);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public int Flags;
        public int Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string UserName;
    }
}
