using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DoomsMagic;

static class Vault
{
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct Credential
    {
        public int Flags, Type;
        public string Target;
        public nint Comment;
        public long Modified;
        public int Size;
        public nint Blob;
        public int Persist, Count;
        public nint Attributes, Alias;
        public string User;
    }
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool CredWrite(ref Credential credential,int flags);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool CredRead(string name,int type,int flags,out nint pointer);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool CredDelete(string name,int type,int flags);
    [DllImport("advapi32.dll")] static extern void CredFree(nint pointer);
    // The words match the Mac vault. The Windows reason travels along as the inner exception.
    static UserIssue Issue(string message,int code) => new(message,new Win32Exception(code));
    public static string Read(string name)
    {
        if (!CredRead("DoomsMagic/"+name,1,0,out var ptr))
        {
            int code=Marshal.GetLastWin32Error();
            if (code == 1168) return "";
            throw Issue("Credential Manager access denied.",code);
        }
        try
        {
            var c = Marshal.PtrToStructure<Credential>(ptr);
            return Marshal.PtrToStringUni(c.Blob,c.Size/2);
        }
        finally { CredFree(ptr); }
    }
    public static void Save(string name,string key)
    {
        if (key == "")
        {
            if (!CredDelete("DoomsMagic/"+name,1,0) && Marshal.GetLastWin32Error() is int code && code != 1168)
                throw Issue("Unable to remove stored key.",code);
            return;
        }
        var c = new Credential { Target="DoomsMagic/"+name, Type=1, Persist=2, User="Doom's Magic",
            Blob=Marshal.StringToCoTaskMemUni(key), Size=key.Length*2 };
        try { if (!CredWrite(ref c,0)) throw Issue("Unable to save API key in Credential Manager.",Marshal.GetLastWin32Error()); }
        finally { Marshal.ZeroFreeCoTaskMemUnicode(c.Blob); }
    }
    /// The Mac spelling of Save, so ported call sites read the same.
    public static void Write(string key,string account) => Save(account,key);
}

/// Keeps profile keys in Credential Manager for the setup model.
sealed class VaultKeyStore : KeyStore
{
    public string Read(string account) => Vault.Read(account);
    public void Write(string key,string account) => Vault.Write(key,account);

    [ModuleInitializer]
    internal static void Register() => ProfileSetupModel.DefaultKeyStore = () => new VaultKeyStore();
}
