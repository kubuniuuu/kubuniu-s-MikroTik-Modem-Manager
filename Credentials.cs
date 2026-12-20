using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace MikroTikPanel;

public static class Credentials
{
    public const string RouterTarget = "Panel modemu MikroTik";
    public const string BtsTarget = "Panel modemu MikroTik - BTSearch API";

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags, Type;
        public string Target, Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint Size;
        public IntPtr Blob;
        public uint Persist, AttributeCount;
        public IntPtr Attributes;
        public string Alias, User;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Read(string target, uint type, uint flags, out IntPtr credential);
    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Write(ref Credential credential, uint flags);
    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Delete(string target, uint type, uint flags);
    [DllImport("advapi32.dll")] private static extern void CredFree(IntPtr pointer);

    public static RouterLogin? Load(string target)
    {
        if (!Read(target, 1, 0, out var pointer))
        {
            int error = Marshal.GetLastWin32Error();
            if (error == 1168) return null;
            throw new Win32Exception(error);
        }
        try
        {
            var record = Marshal.PtrToStructure<Credential>(pointer);
            var bytes = new byte[record.Size];
            Marshal.Copy(record.Blob, bytes, 0, bytes.Length);
            var values = JsonSerializer.Deserialize<string[]>(bytes);
            Array.Clear(bytes);
            return values is { Length: 3 } ? new(values[0], values[1], values[2]) : null;
        }
        finally { CredFree(pointer); }
    }

    public static void Save(string target, RouterLogin login)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { login.Address, login.User, login.Password }));
        if (bytes.Length > 2560) throw new InvalidOperationException("Dane logowania są zbyt długie.");
        IntPtr blob = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var record = new Credential { Type = 1, Target = target, User = login.User, Size = (uint)bytes.Length,
                Blob = blob, Persist = 2, Comment = "", Alias = "" };
            if (!Write(ref record, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            Array.Clear(bytes);
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            Marshal.FreeHGlobal(blob);
        }
    }

    public static void Forget(string target)
    {
        if (!Delete(target, 1, 0) && Marshal.GetLastWin32Error() != 1168)
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }
}
