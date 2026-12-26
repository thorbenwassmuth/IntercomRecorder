using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace IntercomRecorder
{
    // Generic credentials are kept by Windows Credential Manager for this Windows user.
    internal static class CredentialVault
    {
        private const uint Generic = 1;
        private const uint LocalMachine = 2;
        private const int NotFound = 1168;
        internal static string TestPrefix { get; set; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct Credential
        {
            public uint Flags;
            public uint Type;
            [MarshalAs(UnmanagedType.LPWStr)] public string TargetName;
            [MarshalAs(UnmanagedType.LPWStr)] public string Comment;
            public long LastWritten;
            public uint CredentialBlobSize;
            public IntPtr CredentialBlob;
            public uint Persist;
            public uint AttributeCount;
            public IntPtr Attributes;
            [MarshalAs(UnmanagedType.LPWStr)] public string TargetAlias;
            [MarshalAs(UnmanagedType.LPWStr)] public string UserName;
        }

        [DllImport("Advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode,
            SetLastError = true)]
        private static extern bool CredWrite(ref Credential credential, uint flags);

        [DllImport("Advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode,
            SetLastError = true)]
        private static extern bool CredRead(string target, uint type, uint flags,
            out IntPtr credential);

        [DllImport("Advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode,
            SetLastError = true)]
        private static extern bool CredDelete(string target, uint type, uint flags);

        [DllImport("Advapi32.dll", EntryPoint = "CredFree")]
        private static extern void CredFree(IntPtr credential);

        private static string Prefix { get { return TestPrefix ?? "IntercomRecorder"; } }
        public static string Camera(string id) { return Prefix + "/camera/" + id; }
        public static string Ftp(string id) { return Prefix + "/ftp/" + id; }
        public static string Email { get { return Prefix + "/email"; } }

        public static string Read(string target)
        {
            IntPtr pointer;
            if (!CredRead(target, Generic, 0, out pointer))
            {
                int error = Marshal.GetLastWin32Error();
                if (error == NotFound) return null;
                throw new Win32Exception(error, "Windows-Tresor konnte nicht gelesen werden.");
            }
            try
            {
                Credential value = (Credential)Marshal.PtrToStructure(pointer, typeof(Credential));
                if (value.CredentialBlobSize == 0) return "";
                if (value.CredentialBlobSize > 2560 || value.CredentialBlobSize % 2 != 0)
                    throw new InvalidOperationException("Ungültiger Eintrag im Windows-Tresor.");
                byte[] bytes = new byte[value.CredentialBlobSize];
                try
                {
                    Marshal.Copy(value.CredentialBlob, bytes, 0, bytes.Length);
                    return Encoding.Unicode.GetString(bytes);
                }
                finally { Array.Clear(bytes, 0, bytes.Length); }
            }
            finally { CredFree(pointer); }
        }

        public static void Write(string target, string user, string secret)
        {
            if (String.IsNullOrEmpty(secret)) { Delete(target); return; }
            byte[] bytes = Encoding.Unicode.GetBytes(secret);
            if (bytes.Length > 2560) throw new InvalidOperationException(
                "Das Passwort ist für den Windows-Tresor zu lang.");
            IntPtr blob = Marshal.AllocHGlobal(bytes.Length);
            try
            {
                Marshal.Copy(bytes, 0, blob, bytes.Length);
                Credential value = new Credential { Type = Generic, TargetName = target,
                    UserName = user ?? "", CredentialBlob = blob,
                    CredentialBlobSize = (uint)bytes.Length, Persist = LocalMachine };
                if (!CredWrite(ref value, 0)) throw new Win32Exception(
                    Marshal.GetLastWin32Error(), "Passwort konnte nicht im Windows-Tresor gespeichert werden.");
            }
            finally
            {
                for (int i = 0; i < bytes.Length; i++) Marshal.WriteByte(blob, i, 0);
                Marshal.FreeHGlobal(blob);
                Array.Clear(bytes, 0, bytes.Length);
            }
        }

        public static void Delete(string target)
        {
            if (!CredDelete(target, Generic, 0) && Marshal.GetLastWin32Error() != NotFound)
                throw new Win32Exception(Marshal.GetLastWin32Error(),
                    "Passwort konnte nicht aus dem Windows-Tresor entfernt werden.");
        }
    }
}
